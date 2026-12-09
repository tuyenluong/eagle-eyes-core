using System.Globalization;
using System.Net;
using System.Text.Json;
using EagleEyes.Data;
using EagleEyes.Service.Retention;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

/// <summary>
/// The index row goes when the file goes, and a playback request for deleted footage gets a clean "not available":
/// the real retention pass and the real playback endpoint share one SQLite database and one folder of segment files.
/// </summary>
public sealed class PlaybackAfterRetentionTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private const int SegmentBytes = 1000;
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-playret-");
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _root = null!;
    private readonly List<Seg> _segs = [];

    private sealed record Seg(int Index, string Path, DateTimeOffset Start, byte[] Content)
    {
        public DateTimeOffset Mid => Start.AddSeconds(30);
    }

    private sealed class FakeVolume(VolumeState state) : IVolumeInfo
    {
        public VolumeState Read(string directory) => state;
    }

    public async ValueTask InitializeAsync()
    {
        _root = Path.Combine(_temp.FullName, "segments");
        Directory.CreateDirectory(Path.Combine(_root, Cam));
        _db = EagleEyesDb.Options(Path.Combine(_temp.FullName, "vms.db"));
        await using (var db = new EagleEyesDbContext(_db))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Data.Camera { CameraId = Cam, SiteId = "site-test", Name = Cam, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var port = PlaybackEndpointTests.FreePort();
        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={Path.Combine(_temp.FullName, "vms.db")}",
            $"--Recording:OutputRoot={_root}",
        ]);
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    /// <summary>Adds closed 60 s segments, oldest first; <paramref name="firstEndedHoursAgo"/> is how long ago the first one ended.</summary>
    private async Task Seed(int count, double firstEndedHoursAgo, double spacingHours)
    {
        for (var i = 0; i < count; i++)
        {
            var end = Now.AddHours(-(firstEndedHoursAgo - (i * spacingHours)));
            var start = end.AddSeconds(-60);
            var content = new byte[SegmentBytes];
            new Random(100 + i).NextBytes(content);
            var path = Path.Combine(_root, Cam, $"seg{i}.ts");
            await File.WriteAllBytesAsync(path, content, Ct);
            await using var db = new EagleEyesDbContext(_db);
            db.RecordingSegments.Add(new RecordingSegment { CameraId = Cam, Path = path, StartedAt = start, EndedAt = end, SizeBytes = content.Length });
            await db.SaveChangesAsync(Ct);
            _segs.Add(new Seg(i, path, start, content));
        }
    }

    private RetentionPass Pass(VolumeState volume, RetentionOptions options) =>
        new(new DbRetentionSegmentStore(_db), new FakeVolume(volume), Options.Create(new RecordingOptionsRoot { OutputRoot = _root }),
            Options.Create(options), NullLogger<RetentionPass>.Instance);

    private async Task<HttpResponseMessage> Get(DateTimeOffset at) =>
        await _http.GetAsync($"/playback/{Cam}?at={Uri.EscapeDataString(at.ToString("O", CultureInfo.InvariantCulture))}", Ct);

    private async Task AssertServed(Seg s)
    {
        using var r = await Get(s.Mid);
        Assert.True(r.StatusCode is HttpStatusCode.OK or HttpStatusCode.PartialContent, $"segment {s.Index}: {(int)r.StatusCode}");
        Assert.Equal(s.Content, await r.Content.ReadAsByteArrayAsync(Ct));
    }

    private async Task AssertNotAvailable(Seg s, string reason)
    {
        using var r = await Get(s.Mid);
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal("not-available", doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(reason, doc.RootElement.GetProperty("reason").GetString());
    }

    private async Task<HashSet<string>> RowPaths()
    {
        await using var db = new EagleEyesDbContext(_db);
        return (await db.RecordingSegments.AsNoTracking().Select(s => s.Path).ToListAsync(Ct)).ToHashSet();
    }

    private async Task AssertGone(IEnumerable<Seg> gone, IEnumerable<Seg> kept)
    {
        var rows = await RowPaths();
        foreach (var s in gone)
        {
            Assert.False(File.Exists(s.Path), $"file {s.Index} should be gone");
            Assert.DoesNotContain(s.Path, rows);
        }

        foreach (var s in kept)
        {
            Assert.True(File.Exists(s.Path), $"file {s.Index} should remain");
            Assert.Contains(s.Path, rows);
        }
    }

    [Fact]
    public async Task Age_deletion_removes_files_and_rows_and_playback_says_no_footage()
    {
        // Segments end 10, 9, 8 hours ago (past the 2 h limit) and 1, 0.5 hours ago (kept).
        await Seed(3, 10, 1);
        await SeedMore(2, 1, 0.5);
        var old = _segs.Take(3).ToList();
        var kept = _segs.Skip(3).ToList();
        foreach (var s in _segs) await AssertServed(s);

        var result = await Pass(new(1_000_000, 900_000), new RetentionOptions { Enabled = true, MaxAgeHours = 2 }).RunOnceAsync(Now, Ct);

        Assert.Equal(3, result.DeletedByAge);
        Assert.Equal(0, result.Failures);
        await AssertGone(old, kept);
        foreach (var s in old) await AssertNotAvailable(s, "no-footage");
        foreach (var s in kept) await AssertServed(s);
    }

    [Fact]
    public async Task Volume_deletion_removes_the_oldest_and_playback_says_no_footage()
    {
        // All five are recent, so only the volume can delete. Used 9500 of 10000 is above 90%; each segment frees 1000, so two go to reach 80%.
        await Seed(5, 4, 0.5);
        foreach (var s in _segs) await AssertServed(s);

        var result = await Pass(new(10_000, 500), new RetentionOptions { Enabled = true, MaxAgeHours = 168 }).RunOnceAsync(Now, Ct);

        Assert.Equal(0, result.DeletedByAge);
        Assert.Equal(2, result.DeletedByVolume);
        Assert.True(result.VolumeTargetReached);
        await AssertGone(_segs.Take(2), _segs.Skip(2));
        foreach (var s in _segs.Take(2)) await AssertNotAvailable(s, "no-footage");
        foreach (var s in _segs.Skip(2)) await AssertServed(s);
    }

    [Fact]
    public async Task A_file_deleted_before_its_row_is_file_missing_until_the_pass_heals_the_row()
    {
        await Seed(3, 1, 0.25);
        var lost = _segs[1];
        File.Delete(lost.Path);

        await AssertNotAvailable(lost, "file-missing");

        var result = await Pass(new(1_000_000, 900_000), new RetentionOptions { Enabled = true, MaxAgeHours = 168 }).RunOnceAsync(Now, Ct);

        Assert.Equal(1, result.RowsHealed);
        Assert.Equal(0, result.DeletedByAge + result.DeletedByVolume);
        Assert.DoesNotContain(lost.Path, await RowPaths());
        await AssertNotAvailable(lost, "no-footage");
        await AssertServed(_segs[0]);
        await AssertServed(_segs[2]);
    }

    [Fact]
    public async Task Every_deleted_segment_midpoint_gets_404_never_500()
    {
        await Seed(6, 10, 1);
        var gone = _segs.Take(5).ToList();

        await Pass(new(1_000_000, 900_000), new RetentionOptions { Enabled = true, MaxAgeHours = 2 }).RunOnceAsync(Now, Ct);

        foreach (var s in gone)
        {
            using var r = await Get(s.Mid);
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        await AssertServed(_segs[5]);
    }

    /// <summary>Appends segments after those already seeded.</summary>
    private async Task SeedMore(int count, double firstEndedHoursAgo, double spacingHours)
    {
        var offset = _segs.Count;
        for (var i = 0; i < count; i++)
        {
            var end = Now.AddHours(-(firstEndedHoursAgo - (i * spacingHours)));
            var content = new byte[SegmentBytes];
            new Random(200 + offset + i).NextBytes(content);
            var path = Path.Combine(_root, Cam, $"seg{offset + i}.ts");
            await File.WriteAllBytesAsync(path, content, Ct);
            await using var db = new EagleEyesDbContext(_db);
            db.RecordingSegments.Add(new RecordingSegment { CameraId = Cam, Path = path, StartedAt = end.AddSeconds(-60), EndedAt = end, SizeBytes = content.Length });
            await db.SaveChangesAsync(Ct);
            _segs.Add(new Seg(offset + i, path, end.AddSeconds(-60), content));
        }
    }
}
