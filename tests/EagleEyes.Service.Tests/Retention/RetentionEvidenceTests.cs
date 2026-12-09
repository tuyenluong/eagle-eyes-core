using EagleEyes.Service.Retention;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

public sealed class RetentionEvidenceTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
    private readonly string _base = Path.Combine(Path.GetTempPath(), "retention-ev-" + Guid.NewGuid().ToString("N"));
    private string Segments => Path.Combine(_base, "segments");

    public RetentionEvidenceTests()
    {
        Directory.CreateDirectory(Segments);
        Directory.CreateDirectory(Path.Combine(_base, "clips"));
        Directory.CreateDirectory(Path.Combine(_base, "snapshots"));
    }

    public void Dispose()
    {
        foreach (var d in Directory.EnumerateDirectories(_base, "*", SearchOption.AllDirectories))
        {
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(d, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Directory.Delete(_base, true);
    }

    private sealed class FakeStore(List<RetentionCandidate> rows) : IRetentionSegmentStore
    {
        public List<RetentionCandidate> Rows { get; } = rows;
        public Task<IReadOnlyList<RetentionCandidate>> LoadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RetentionCandidate>>(Rows.ToList());
        public Task DeleteAsync(long id, CancellationToken ct)
        {
            Rows.RemoveAll(r => r.Id == id);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeVolume(VolumeState state) : IVolumeInfo
    {
        public VolumeState Read(string directory) => state;
    }

    private sealed record Entry(LogLevel Level, string Message);

    private sealed class ListLogger : ILogger<RetentionPass>
    {
        public List<Entry> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add(new Entry(logLevel, formatter(state, exception)));
    }

    private static RetentionCandidate Row(long id, string cam, string path, double hoursAgo, long size = 10) =>
        new(id, cam, path, Now.AddHours(-hoursAgo - 0.01), Now.AddHours(-hoursAgo), size);

    private RetentionPass Pass(FakeStore store, VolumeState vol, ILogger<RetentionPass> log, int maxAgeHours = 24) =>
        new(store, new FakeVolume(vol), Options.Create(new RecordingOptionsRoot { OutputRoot = Segments }),
            Options.Create(new RetentionOptions { MaxAgeHours = maxAgeHours }), log);

    private string Make(string dir, string name)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllText(path, "x");
        return path;
    }

    [Fact]
    public async Task Event_clip_and_snapshot_survive_segment_retention()
    {
        var clip = Make(Path.Combine(_base, "clips"), "event-1.mp4");
        var snap = Make(Path.Combine(_base, "snapshots"), "event-1.jpg");
        var s1 = Make(Segments, "a-1.ts");
        var s2 = Make(Segments, "a-2.ts");
        var s3 = Make(Segments, "a-3.ts"); // newest of the camera
        var escape = Path.Combine(Segments, "..", "clips", "event-1.mp4");
        var store = new FakeStore(
        [
            Row(1, "a", s1, 100), Row(2, "a", s2, 90), Row(3, "a", s3, 80),
            Row(10, "a", clip, 200), Row(11, "a", snap, 200), Row(12, "a", escape, 200),
        ]);

        // Volume at 99% and everything older than the one-hour maximum age.
        var r = await Pass(store, new VolumeState(1000, 10), new ListLogger(), maxAgeHours: 1)
            .RunOnceAsync(Now, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(clip));
        Assert.True(File.Exists(snap));
        Assert.Equal([3L, 10L, 11L, 12L], store.Rows.Select(x => x.Id).Order());
        Assert.False(File.Exists(s1));
        Assert.False(File.Exists(s2));
        Assert.True(File.Exists(s3));
        Assert.Equal(2, r.DeletedByAge + r.DeletedByVolume);
    }

    [Fact]
    public async Task Stray_row_with_missing_clip_file_outside_root_is_not_healed()
    {
        var escape = Path.Combine(Segments, "..", "clips", "gone.mp4");
        var newest = Make(Segments, "a-1.ts");
        var store = new FakeStore([Row(1, "a", newest, 1), Row(2, "a", escape, 1)]);
        var r = await Pass(store, new VolumeState(1000, 900), new ListLogger()).RunOnceAsync(Now, TestContext.Current.CancellationToken);
        Assert.Equal(0, r.RowsHealed);
        Assert.Equal(2, store.Rows.Count);
    }

    [Fact]
    public async Task Every_deletion_is_logged_once_with_camera_file_and_reason()
    {
        var log = new ListLogger();
        var ageOld = Make(Segments, "cam-age-1.ts");
        var ageNewest = Make(Segments, "cam-age-2.ts");
        var volOld = Make(Segments, "cam-vol-1.ts");
        var volNewest = Make(Segments, "cam-vol-2.ts");
        var missing = Path.Combine(Segments, "cam-gone-1.ts");
        var goneNewest = Make(Segments, "cam-gone-2.ts");
        var store = new FakeStore(
        [
            Row(1, "cam-age", ageOld, 48, 1), Row(2, "cam-age", ageNewest, 1, 1),
            Row(3, "cam-vol", volOld, 5, 400), Row(4, "cam-vol", volNewest, 1, 1),
            Row(5, "cam-gone", missing, 3), Row(6, "cam-gone", goneNewest, 1),
        ]);

        // 95% used: age deletes 1 byte, volume deletes the 400-byte segment to reach the low-water mark.
        var r = await Pass(store, new VolumeState(1000, 50), log).RunOnceAsync(Now, TestContext.Current.CancellationToken);

        Assert.Equal(1, r.DeletedByAge);
        Assert.Equal(1, r.DeletedByVolume);
        Assert.Equal(1, r.RowsHealed);
        var info = log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Equal(3, info.Count);
        Assert.Single(info, m => m.Contains("cam-age") && m.Contains("cam-age-1.ts") && m.Contains("Age"));
        Assert.Single(info, m => m.Contains("cam-vol") && m.Contains("cam-vol-1.ts") && m.Contains("Volume"));
        Assert.Single(info, m => m.Contains("cam-gone") && m.Contains("cam-gone-1.ts") && m.Contains("Missing"));
        Assert.DoesNotContain(log.Entries, e => e.Level > LogLevel.Information);
    }

    [Fact]
    public async Task Failed_delete_is_a_warning_and_not_a_deleted_entry()
    {
        if (OperatingSystem.IsWindows()) return;
        var log = new ListLogger();
        var locked = Path.Combine(Segments, "locked");
        Directory.CreateDirectory(locked);
        var bad = Make(locked, "stuck-1.ts");
        var good = Make(Segments, "ok-1.ts");
        var newest = Make(Segments, "ok-2.ts");
        var newestStuck = Make(Segments, "stuck-2.ts");
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var store = new FakeStore([Row(1, "stuck", bad, 72), Row(2, "ok", good, 60), Row(3, "ok", newest, 1), Row(4, "stuck", newestStuck, 1)]);

        var r = await Pass(store, new VolumeState(1000, 900), log).RunOnceAsync(Now, TestContext.Current.CancellationToken);

        Assert.Equal(1, r.Failures);
        var warn = Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
        Assert.Contains("stuck-1.ts", warn.Message);
        var info = log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message).ToList();
        Assert.Single(info);
        Assert.Contains("ok-1.ts", info[0]);
        Assert.DoesNotContain(info, m => m.Contains("stuck-1.ts"));
    }
}
