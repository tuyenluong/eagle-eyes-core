using System.Diagnostics;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Clips;
using EagleEyes.Service.Recording;
using EagleEyes.Service.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

/// <summary>
/// Criterion 5: a real retention pass deletes the oldest real segment files and rows, then an event whose window
/// lay in that footage is refused permanently by the real worker, while an event in the surviving footage still gets its clip.
/// </summary>
public sealed class ClipAfterRetentionLiveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-clipret-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string? Find(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    private static async Task<string> Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync(Ct);
        var e = p.StandardError.ReadToEndAsync(Ct);
        await p.WaitForExitAsync(Ct);
        Assert.True(p.ExitCode == 0, await e);
        return await o;
    }

    private static string SkipNull(string reason)
    {
        Assert.Skip(reason);
        return "";
    }

    private sealed class FixedVolume : IVolumeInfo
    {
        // Constraint: the volume is reported nearly empty so only the age rule can delete, whatever the host disk holds.
        public VolumeState Read(string directory) => new(1_000_000_000, 900_000_000);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Text)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    /// <summary>Counts how often segments are read, so a retry would show.</summary>
    private sealed class CountingEvents(IClipEventStore inner) : IClipEventStore
    {
        public int Loads { get; private set; }
        public Task<IReadOnlyList<ClipSegment>> LoadSegmentsAsync(string cameraId, CancellationToken ct) { Loads++; return inner.LoadSegmentsAsync(cameraId, ct); }
        public Task<string?> GetClipRefAsync(long id, CancellationToken ct) => inner.GetClipRefAsync(id, ct);
        public Task<bool> SetClipRefIfEmptyAsync(long id, string clipRef, CancellationToken ct) => inner.SetClipRefIfEmptyAsync(id, clipRef, ct);
    }

    [Fact]
    public async Task Event_in_footage_deleted_by_retention_is_refused_once_while_an_event_in_surviving_footage_gets_a_clip()
    {
        var ffmpeg = Find("ffmpeg") ?? SkipNull("ffmpeg is not on PATH");
        var ffprobe = Find("ffprobe") ?? SkipNull("ffprobe is not on PATH");
        if (!(await Run(ffmpeg, "-hide_banner", "-encoders")).Contains("libx264", StringComparison.Ordinal)) Assert.Skip("ffmpeg has no libx264 encoder");

        var segmentRoot = Path.Combine(_dir, "segments");
        var camDir = Path.Combine(segmentRoot, "cam-1");
        Directory.CreateDirectory(camDir);
        // 4 real segments of 3 s, keyframe every 1 s.
        await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=10:duration=12",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "segment", "-segment_format", "mpegts", "-segment_time", "3", "-reset_timestamps", "1", Path.Combine(camDir, "seg%d.ts"));

        var now = DateTimeOffset.UtcNow;
        var old = now.AddHours(-5); // segments 0 and 1 ended hours ago, past the 1 h limit
        var recent = now.AddSeconds(-30); // segments 2 and 3 ended seconds ago
        var starts = new[] { old, old.AddSeconds(3), recent, recent.AddSeconds(3) };

        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        long oldEventId, newEventId;
        await using (var db = new EagleEyesDbContext(options))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Data.Camera { CameraId = "cam-1", SiteId = "site-test", Name = "cam-1", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var writer = new DbSegmentIndexWriter(options, NullLogger<DbSegmentIndexWriter>.Instance);
        for (var i = 0; i < 4; i++)
            Assert.True(await writer.RecordClosedAsync(new CameraId("cam-1"), new ClosedSegment(Path.Combine(camDir, $"seg{i}.ts"), starts[i], starts[i].AddSeconds(3)), Ct));

        await using (var db = new EagleEyesDbContext(options))
        {
            var oldEvent = new Event { EventId = "evt-old", CameraId = "cam-1", ModuleIdVersion = "mod@1", EventClass = "person", TsUtc = old.AddSeconds(4.5), Confidence = 0.9, SchemaVersion = 1, ReceivedAt = DateTimeOffset.UtcNow };
            var newEvent = new Event { EventId = "evt-new", CameraId = "cam-1", ModuleIdVersion = "mod@1", EventClass = "person", TsUtc = recent.AddSeconds(4.5), Confidence = 0.9, SchemaVersion = 1, ReceivedAt = DateTimeOffset.UtcNow };
            db.Events.AddRange(oldEvent, newEvent);
            await db.SaveChangesAsync(Ct);
            oldEventId = oldEvent.Id;
            newEventId = newEvent.Id;
        }

        var retentionStore = new DbRetentionSegmentStore(options);
        var pass = new RetentionPass(retentionStore, new FixedVolume(), Options.Create(new RecordingOptionsRoot { OutputRoot = segmentRoot }),
            Options.Create(new RetentionOptions { Enabled = true, MaxAgeHours = 1 }), NullLogger<RetentionPass>.Instance);
        var result = await pass.RunOnceAsync(now, Ct);
        Assert.Equal(2, result.DeletedByAge);
        Assert.Equal(0, result.Failures);
        Assert.False(File.Exists(Path.Combine(camDir, "seg0.ts")));
        Assert.False(File.Exists(Path.Combine(camDir, "seg1.ts")));
        Assert.True(File.Exists(Path.Combine(camDir, "seg2.ts")));
        Assert.Equal(2, (await retentionStore.LoadAsync(Ct)).Count);

        var log = new ListLogger<ClipExtractionWorker>();
        var events = new CountingEvents(new DbClipEventStore(options));
        var store = new FilesystemObjectStore(Path.Combine(_dir, "store"));
        var worker = new ClipExtractionWorker(
            new ClipExtractionQueue(4, NullLogger<ClipExtractionQueue>.Instance),
            events,
            new FfmpegClipMaker(new FfmpegClipCutter(ffmpeg, ffprobe)),
            store,
            Options.Create(new ClipExtractionOptions { Enabled = true, PreSeconds = 1, PostSeconds = 1, MaxAttempts = 3, RetryDelaySeconds = 0 }),
            TimeProvider.System,
            log);

        // The event in deleted footage: the rows are gone, so the planner finds no footage. Not retried.
        Assert.False(await worker.ProcessAsync(new ClipExtractionRequest(oldEventId, "cam-1", old.AddSeconds(4.5)), Ct));
        Assert.Equal(1, events.Loads);
        var warnings = log.Entries.Where(e => e.Level == LogLevel.Warning).ToList();
        var warning = Assert.Single(warnings);
        Assert.Contains(oldEventId.ToString(System.Globalization.CultureInfo.InvariantCulture), warning.Text, StringComparison.Ordinal);
        Assert.Contains(nameof(ClipUnavailableReason.NoFootage), warning.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(log.Entries, e => e.Level >= LogLevel.Error);
        Console.WriteLine("LIVE retention refusal warning: " + warning.Text);

        // The control: the event in surviving footage gets its clip in the same run.
        Assert.True(await worker.ProcessAsync(new ClipExtractionRequest(newEventId, "cam-1", recent.AddSeconds(4.5)), Ct));

        await using var check = new EagleEyesDbContext(options);
        Assert.True(string.IsNullOrEmpty((await check.Events.SingleAsync(e => e.Id == oldEventId, Ct)).ClipRef));
        Assert.Equal($"cam-1/{newEventId}/clip.mp4", (await check.Events.SingleAsync(e => e.Id == newEventId, Ct)).ClipRef);
        await using var clip = await store.OpenReadAsync($"cam-1/{newEventId}/clip.mp4", Ct);
        Assert.NotNull(clip);
        Assert.True(clip!.Length > 1000);
        Assert.Null(await store.OpenReadAsync($"cam-1/{oldEventId}/clip.mp4", Ct));
        Assert.Single(log.Entries, e => e.Level == LogLevel.Warning);
    }
}
