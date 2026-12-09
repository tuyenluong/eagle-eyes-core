using System.Diagnostics;
using System.Diagnostics.Metrics;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Clips;
using EagleEyes.Service.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

/// <summary>
/// The Hybrid clip ring against real ffmpeg: the real clip maker holds its lease while ffmpeg runs, the unchanged cutter
/// cuts a correct clip from ring segments, and the ring's disk use is published as a gauge that falls when the pass trims it.
/// </summary>
public sealed class HybridRingLiveTests : IDisposable
{
    private const int Fps = 10;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-ring-" + Guid.NewGuid().ToString("N")[..8]);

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

    private sealed record Tools(string Ffmpeg, string Ffprobe);

    private async Task<Tools> RequireTools()
    {
        var ffmpeg = Find("ffmpeg") ?? SkipNull("ffmpeg is not on PATH");
        var ffprobe = Find("ffprobe") ?? SkipNull("ffprobe is not on PATH");
        if (!(await Run(ffmpeg, "-hide_banner", "-encoders")).Contains("libx264", StringComparison.Ordinal)) Assert.Skip("ffmpeg has no libx264 encoder");
        return new Tools(ffmpeg, ffprobe);
    }

    /// <summary>Four real 3 s segments, keyframe every second, in <c>segments/cam-1</c>.</summary>
    private async Task<string> MakeSegments(Tools t)
    {
        var camDir = Path.Combine(_dir, "segments", "cam-1");
        Directory.CreateDirectory(camDir);
        await Run(t.Ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc=size=160x120:rate={Fps}:duration=12",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "segment", "-segment_format", "mpegts", "-segment_time", "3", "-reset_timestamps", "1", Path.Combine(camDir, "seg%d.ts"));
        return camDir;
    }

    /// <summary>A Hybrid-by-site camera with a ring age, its four segment rows from <paramref name="first"/>, and one event row.</summary>
    private async Task<(DbContextOptions<EagleEyesDbContext> Options, long EventRowId)> SeedHybrid(string camDir, DateTimeOffset first, double eventSeconds, int ringMinutes)
    {
        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        await using var db = new EagleEyesDbContext(options);
        await db.Database.MigrateAsync(Ct);
        db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", RecordingMode = RecordingMode.Hybrid, CreatedAt = DateTimeOffset.UtcNow });
        db.Cameras.Add(new Camera { CameraId = "cam-1", SiteId = "site-test", Name = "cam-1", RingRetentionMinutes = ringMinutes, CreatedAt = DateTimeOffset.UtcNow });
        for (var i = 0; i < 4; i++)
        {
            var path = Path.Combine(camDir, $"seg{i}.ts");
            db.RecordingSegments.Add(new RecordingSegment { CameraId = "cam-1", Path = path, StartedAt = first.AddSeconds(3 * i), EndedAt = first.AddSeconds(3 * i + 3), SizeBytes = new FileInfo(path).Length });
        }

        var row = new Event { EventId = "evt-ring", CameraId = "cam-1", ModuleIdVersion = "mod@1", EventClass = "person", TsUtc = first.AddSeconds(eventSeconds), Confidence = 0.9, SchemaVersion = 1, ReceivedAt = DateTimeOffset.UtcNow };
        db.Events.Add(row);
        await db.SaveChangesAsync(Ct);
        return (options, row.Id);
    }

    private ClipExtractionWorker Worker(DbContextOptions<EagleEyesDbContext> options, Tools t, SegmentLeases leases, string? ffmpegOverride, FilesystemObjectStore store) =>
        new(new ClipExtractionQueue(4, NullLogger<ClipExtractionQueue>.Instance),
            new DbClipEventStore(options),
            new FfmpegClipMaker(new FfmpegClipCutter(ffmpegOverride ?? t.Ffmpeg, t.Ffprobe), leases),
            store,
            Options.Create(new ClipExtractionOptions { Enabled = true, PreSeconds = 1, PostSeconds = 1, RetryDelaySeconds = 0 }),
            TimeProvider.System,
            NullLogger<ClipExtractionWorker>.Instance);

    private RetentionPass Pass(DbContextOptions<EagleEyesDbContext> options, SegmentLeases leases, RetentionMetrics? metrics = null) =>
        new(new DbRetentionSegmentStore(options), new FixedVolume(), Options.Create(new RecordingOptionsRoot { OutputRoot = Path.Combine(_dir, "segments") }),
            Options.Create(new RetentionOptions { Enabled = true, MaxAgeHours = 24 }), NullLogger<RetentionPass>.Instance, leases, metrics);

    private static async Task<List<string>> FrameHashes(string ffmpeg, string file)
    {
        var text = await Run(ffmpeg, "-hide_banner", "-nostdin", "-loglevel", "error", "-i", file, "-map", "0:v:0", "-f", "framemd5", "-");
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => !l.StartsWith('#')).Select(l => l[(l.LastIndexOf(',') + 1)..].Trim()).ToList();
    }

    [Fact]
    public async Task Real_clip_maker_holds_the_lease_while_ffmpeg_runs_and_retention_leaves_those_segments_until_the_cut_ends()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("the ffmpeg wrapper is a shell script");
        var tools = await RequireTools();
        var camDir = await MakeSegments(tools);

        // Constraint: the cut must be observable while it runs. The cutter is given a wrapper that signals when the real
        // ffmpeg is about to start, waits for a release file, then execs the real ffmpeg with the same arguments.
        var started = Path.Combine(_dir, "ffmpeg-started");
        var release = Path.Combine(_dir, "ffmpeg-release");
        var wrapper = Path.Combine(_dir, "ffmpeg-wrapper.sh");
        await File.WriteAllTextAsync(wrapper, $"#!/bin/sh\ntouch '{started}'\nwhile [ ! -f '{release}' ]; do sleep 0.05; done\nexec '{tools.Ffmpeg}' \"$@\"\n", Ct);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(wrapper, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        // All four segments ended hours ago, past a 1 minute ring; seg3 is the newest, which the planner never deletes.
        var first = DateTimeOffset.UtcNow.AddHours(-2);
        var (options, rowId) = await SeedHybrid(camDir, first, 3.5, ringMinutes: 1); // window 2.5..4.5 s spans seg0 and seg1
        var leases = new SegmentLeases();
        var store = new FilesystemObjectStore(Path.Combine(_dir, "store"));
        var worker = Worker(options, tools, leases, wrapper, store);
        var seg = Enumerable.Range(0, 4).Select(i => Path.Combine(camDir, $"seg{i}.ts")).ToArray();

        var cut = worker.ProcessAsync(new ClipExtractionRequest(rowId, "cam-1", first.AddSeconds(3.5)), Ct);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (!File.Exists(started) && DateTime.UtcNow < deadline) await Task.Delay(20, Ct);
        Assert.True(File.Exists(started), "the cut never reached ffmpeg");
        Assert.False(cut.IsCompleted);

        // During the real ffmpeg cut: the segments it reads are leased, the retention pass skips them, the unread one goes.
        Assert.True(leases.IsLeased(seg[0]));
        Assert.True(leases.IsLeased(seg[1]));
        Assert.False(leases.IsLeased(seg[2]));
        var during = await Pass(options, leases).RunOnceAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Equal(2, during.SkippedLeased);
        Assert.Equal(1, during.DeletedByAge);
        Assert.True(File.Exists(seg[0]));
        Assert.True(File.Exists(seg[1]));
        Assert.False(File.Exists(seg[2]));
        Assert.True(File.Exists(seg[3]));

        await File.WriteAllTextAsync(release, "", Ct);
        Assert.True(await cut);
        Assert.False(leases.IsLeased(seg[0]));
        Assert.False(leases.IsLeased(seg[1]));
        await using (var clip = await store.OpenReadAsync($"cam-1/{rowId}/clip.mp4", Ct)) Assert.True(clip!.Length > 1000);

        var after = await Pass(options, leases).RunOnceAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Equal(2, after.DeletedByAge);
        Assert.Equal(0, after.SkippedLeased);
        Assert.False(File.Exists(seg[0]));
        Assert.False(File.Exists(seg[1]));
        Assert.True(File.Exists(seg[3]));
    }

    [Fact]
    public async Task Unchanged_cutter_cuts_a_correct_clip_from_ring_segments_of_a_hybrid_camera()
    {
        var tools = await RequireTools();
        var camDir = await MakeSegments(tools);
        var source = new List<string>();
        for (var i = 0; i < 4; i++) source.AddRange(await FrameHashes(tools.Ffmpeg, Path.Combine(camDir, $"seg{i}.ts")));
        Assert.Equal(12 * Fps, source.Count);

        // The ring holds the last 30 minutes: these segments ended seconds ago, so the pass keeps all of them.
        var first = DateTimeOffset.UtcNow.AddSeconds(-30);
        var (options, rowId) = await SeedHybrid(camDir, first, 4.5, ringMinutes: 30); // window 3.5..5.5 s inside seg1
        await using (var db = new EagleEyesDbContext(options))
        {
            var c = await db.Cameras.Include(x => x.Site).SingleAsync(x => x.CameraId == "cam-1", Ct);
            Assert.Equal(RecordingMode.Hybrid, RecordingModes.Effective(c.RecordingModeOverride, c.Site!.RecordingMode));
        }

        var leases = new SegmentLeases();
        var pass = await Pass(options, leases).RunOnceAsync(DateTimeOffset.UtcNow, Ct);
        Assert.Equal(0, pass.DeletedByAge);

        var store = new FilesystemObjectStore(Path.Combine(_dir, "store"));
        Assert.True(await Worker(options, tools, leases, null, store).ProcessAsync(new ClipExtractionRequest(rowId, "cam-1", first.AddSeconds(4.5)), Ct));

        var clipFile = Path.Combine(_dir, "out.mp4");
        await using (var read = await store.OpenReadAsync($"cam-1/{rowId}/clip.mp4", Ct))
        {
            Assert.NotNull(read);
            await using var w = File.Create(clipFile);
            await read!.CopyToAsync(w, Ct);
        }

        var hashes = await FrameHashes(tools.Ffmpeg, clipFile);
        var start = source.IndexOf(hashes[0]);
        Assert.True(start >= 0, "the first clip frame is not a source frame");
        for (var i = 0; i < hashes.Count; i++) Assert.Equal(source[start + i], hashes[i]); // a contiguous run of the ring's frames
        var startError = (double)start / Fps - 3.5;
        var endError = (double)(start + hashes.Count) / Fps - 5.5;
        Assert.InRange(startError, -1.001, 0.001); // never late, less than one keyframe interval early
        Assert.True(endError >= -1.0 / Fps - 0.001, $"clip ends {endError:F3} s early");
        await using var snap = await store.OpenReadAsync($"cam-1/{rowId}/snapshot.jpg", Ct);
        var head = new byte[3];
        await snap!.ReadExactlyAsync(head, Ct);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, head);
    }

    [Fact]
    public async Task Ring_bytes_gauge_reports_each_ring_camera_and_falls_after_the_pass_trims_it_to_its_age()
    {
        // No ffmpeg needed: plain files stand in for segments; the gauge only reads sizes.
        var camDir = Path.Combine(_dir, "segments", "cam-1");
        Directory.CreateDirectory(camDir);
        var now = DateTimeOffset.UtcNow;
        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        await using (var db = new EagleEyesDbContext(options))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", RecordingMode = RecordingMode.Hybrid, CreatedAt = now });
            db.Cameras.Add(new Camera { CameraId = "cam-1", SiteId = "site-test", Name = "cam-1", RingRetentionMinutes = 10, CreatedAt = now });
            db.Cameras.Add(new Camera { CameraId = "cam-2", SiteId = "site-test", Name = "cam-2", CreatedAt = now, RecordingModeOverride = RecordingMode.NVR, RingRetentionMinutes = 10 });
            // cam-1: three 1000 byte files, two past the 10 minute ring. cam-2 is not a ring camera.
            var minutesAgo = new[] { 60, 30, 2 };
            for (var i = 0; i < 3; i++)
            {
                var path = Path.Combine(camDir, $"s{i}.ts");
                await File.WriteAllBytesAsync(path, new byte[1000], Ct);
                db.RecordingSegments.Add(new RecordingSegment { CameraId = "cam-1", Path = path, StartedAt = now.AddMinutes(-minutesAgo[i] - 1), EndedAt = now.AddMinutes(-minutesAgo[i]), SizeBytes = 1000 });
            }

            var other = Path.Combine(camDir, "other.ts");
            await File.WriteAllBytesAsync(other, new byte[500], Ct);
            db.RecordingSegments.Add(new RecordingSegment { CameraId = "cam-2", Path = other, StartedAt = now.AddMinutes(-2), EndedAt = now.AddMinutes(-1), SizeBytes = 500 });
            await db.SaveChangesAsync(Ct);
        }

        using var metrics = new RetentionMetrics();
        var seen = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (inst, l) =>
        {
            if (inst.Meter.Name == RetentionMetrics.MeterName && inst.Name == RetentionMetrics.RingBytesName) l.EnableMeasurementEvents(inst);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var tag in tags) if (tag.Key == "camera") seen[(string)tag.Value!] = value;
        });
        listener.Start();

        // Before any pass nothing is published.
        listener.RecordObservableInstruments();
        Assert.Empty(seen);

        // The first pass is held back by a lease on the two old files, so the gauge is first read at the full size.
        var leases = new SegmentLeases();
        var pass = Pass(options, leases, metrics);
        using (leases.Acquire([Path.Combine(camDir, "s0.ts"), Path.Combine(camDir, "s1.ts")]))
        {
            var held = await pass.RunOnceAsync(now, Ct);
            Assert.Equal(2, held.SkippedLeased);
        }

        listener.RecordObservableInstruments();
        Assert.Equal(3000, seen["cam-1"]);
        Assert.DoesNotContain("cam-2", seen.Keys);

        var trimmed = await pass.RunOnceAsync(now, Ct);
        Assert.Equal(2, trimmed.DeletedByAge);
        listener.RecordObservableInstruments();
        Assert.Equal(1000, seen["cam-1"]); // fell: only the segment inside the ring age is held
        Assert.True(File.Exists(Path.Combine(camDir, "s2.ts")));
        Assert.False(File.Exists(Path.Combine(camDir, "s0.ts")));
    }
}
