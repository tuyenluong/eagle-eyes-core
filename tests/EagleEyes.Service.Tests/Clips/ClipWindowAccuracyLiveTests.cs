using System.Diagnostics;
using System.Globalization;
using EagleEyes.Data;
using EagleEyes.Service.Clips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Clips;

/// <summary>
/// Criterion 1 end to end: from an event time, through the real worker, planner, cutter and object store, how far
/// the stored clip's real first and last frame sit from the requested window. The true first frame is found by
/// matching decoded frame hashes of the stored clip against the source segments, not by trusting the cutter's own claim.
/// </summary>
public sealed class ClipWindowAccuracyLiveTests(ITestOutputHelper output) : IDisposable
{
    private const int Fps = 10;
    private const double KeyInterval = 1.0;
    private const double Pre = 1.0;
    private const double Post = 1.0;
    private const double Frame = 1.0 / Fps;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-clipacc-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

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

    /// <summary>The md5 of every decoded video frame, in order.</summary>
    private static async Task<List<string>> FrameHashes(string ffmpeg, string file)
    {
        var text = await Run(ffmpeg, "-hide_banner", "-nostdin", "-loglevel", "error", "-i", file, "-map", "0:v:0", "-f", "framemd5", "-");
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(l => !l.StartsWith('#'))
            .Select(l => l[(l.LastIndexOf(',') + 1)..].Trim()).ToList();
    }

    private static double Median(List<double> sorted) =>
        sorted.Count % 2 == 1 ? sorted[sorted.Count / 2] : (sorted[sorted.Count / 2 - 1] + sorted[sorted.Count / 2]) / 2;

    private static List<double> EventTimes()
    {
        var times = new List<double>();
        var rng = new Random(20261208); // fixed seed: the same cuts on every run
        for (var i = 0; i < 8; i++) times.Add(Math.Round(1.05 + rng.NextDouble() * 6.9, 4)); // off grid
        foreach (var k in new[] { 1, 2, 3, 4, 5, 6 }) times.Add(k + Pre + 0.02); // requested start just after a keyframe
        foreach (var k in new[] { 2, 3, 4, 5, 6 }) times.Add(k + Pre - 0.02); // requested start just before a keyframe
        times.AddRange([2.5, 2.97, 3.0, 3.03, 3.5, 5.5, 5.99, 6.0, 6.5]); // windows crossing a segment boundary
        times.AddRange([2.0, 4.0]); // requested start exactly on a keyframe
        return times;
    }

    [Fact]
    public async Task Stored_clip_starts_never_late_and_at_most_one_keyframe_interval_early_and_ends_on_time()
    {
        var ffmpeg = Find("ffmpeg") ?? SkipNull("ffmpeg is not on PATH");
        var ffprobe = Find("ffprobe") ?? SkipNull("ffprobe is not on PATH");
        if (!(await Run(ffmpeg, "-hide_banner", "-encoders")).Contains("libx264", StringComparison.Ordinal)) Assert.Skip("ffmpeg has no libx264 encoder");

        Directory.CreateDirectory(_dir);
        // 3 segments of 3 s, keyframe every 1 s, as the segment muxer writes them.
        await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc=size=160x120:rate={Fps}:duration=9",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "segment", "-segment_format", "mpegts", "-segment_time", "3", "-reset_timestamps", "1", Path.Combine(_dir, "seg%d.ts"));

        // Ground truth: the decoded frames of all segments in order; frame i is at i / Fps after T0.
        var source = new List<string>();
        for (var i = 0; i < 3; i++) source.AddRange(await FrameHashes(ffmpeg, Path.Combine(_dir, $"seg{i}.ts")));
        Assert.Equal(9 * Fps, source.Count);
        Assert.Equal(source.Count, source.Distinct().Count()); // every frame is identifiable by its hash

        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        var times = EventTimes();
        var rowIds = new List<long>();
        await using (var db = new EagleEyesDbContext(options))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Camera { CameraId = "cam-1", SiteId = "site-test", Name = "cam-1", CreatedAt = DateTimeOffset.UtcNow });
            for (var i = 0; i < 3; i++)
                db.RecordingSegments.Add(new RecordingSegment { CameraId = "cam-1", Path = Path.Combine(_dir, $"seg{i}.ts"), StartedAt = T0.AddSeconds(3 * i), EndedAt = T0.AddSeconds(3 * i + 3) });
            var events = times.Select((t, i) => new Event
            {
                EventId = $"evt-acc-{i}", CameraId = "cam-1", ModuleIdVersion = "mod@1", EventClass = "person",
                TsUtc = T0.AddSeconds(t), Confidence = 0.9, SchemaVersion = 1, ReceivedAt = DateTimeOffset.UtcNow,
            }).ToList();
            db.Events.AddRange(events);
            await db.SaveChangesAsync(Ct);
            rowIds.AddRange(events.Select(e => e.Id));
        }

        var store = new FilesystemObjectStore(Path.Combine(_dir, "store"));
        var log = new ListLogger();
        var worker = new ClipExtractionWorker(
            new ClipExtractionQueue(4, NullLogger<ClipExtractionQueue>.Instance),
            new DbClipEventStore(options),
            new FfmpegClipMaker(new FfmpegClipCutter(ffmpeg, ffprobe)),
            store,
            Options.Create(new ClipExtractionOptions { Enabled = true, PreSeconds = (int)Pre, PostSeconds = (int)Post, RetryDelaySeconds = 0 }),
            TimeProvider.System,
            log);

        var starts = new List<double>();
        var ends = new List<double>();
        var failures = new List<string>();
        for (var n = 0; n < times.Count; n++)
        {
            var t = times[n];
            var eventTime = T0.AddSeconds(t);
            Assert.True(await worker.ProcessAsync(new ClipExtractionRequest(rowIds[n], "cam-1", eventTime), Ct), $"event at {t}: no clip; log: {string.Join(" | ", log.Entries)}");

            var clipFile = Path.Combine(_dir, $"out{n}.mp4");
            await using (var read = await store.OpenReadAsync($"cam-1/{rowIds[n]}/clip.mp4", Ct))
            {
                Assert.NotNull(read);
                await using var w = File.Create(clipFile);
                await read!.CopyToAsync(w, Ct);
            }

            var hashes = await FrameHashes(ffmpeg, clipFile);
            var first = source.IndexOf(hashes[0]);
            Assert.True(first >= 0, $"event at {t}: the first frame of the clip is not a source frame");
            for (var i = 0; i < hashes.Count; i++) Assert.Equal(source[first + i], hashes[i]); // the clip is a contiguous run of source frames

            var actualStart = (double)first / Fps;
            var actualEnd = (double)(first + hashes.Count) / Fps;
            var startError = actualStart - (t - Pre);
            var endError = actualEnd - (t + Post);
            starts.Add(startError);
            ends.Add(endError);
            output.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"event {t,7:F3}s  requested {t - Pre,6:F3}..{t + Post,6:F3}  actual {actualStart,5:F2}..{actualEnd,5:F2}  startErr {startError,7:F3}  endErr {endError,7:F3}  frames {hashes.Count}"));

            // The stored start is a frame time at or before the keyframe at or before the requested start, so it is never
            // late and less than one keyframe interval early. A requested start that sits on a frame boundary is early by
            // at most the interval minus one frame; an off-grid start can fall just before the next keyframe's frame.
            var onGrid = Math.Abs((t - Pre) / Frame - Math.Round((t - Pre) / Frame)) < 1e-6;
            var lowest = onGrid ? -(KeyInterval - Frame) - Frame / 2 : -KeyInterval - 0.001;
            if (startError > 0.001 || startError < lowest) failures.Add($"event {t}: start error {startError:F3} outside [{lowest:F3}, 0]");
            if (endError < -Frame - 0.001) failures.Add($"event {t}: end error {endError:F3} is early by more than one frame");
        }

        starts.Sort();
        ends.Sort();
        output.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"SUMMARY cuts {times.Count}, fps {Fps}, keyframe interval {KeyInterval}s, pre {Pre}s, post {Post}s. startErr min {starts[0]:F3} median {Median(starts):F3} max {starts[^1]:F3}; endErr min {ends[0]:F3} median {Median(ends):F3} max {ends[^1]:F3}"));
        Assert.True(times.Count >= 20);
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private sealed class ListLogger : ILogger<ClipExtractionWorker>
    {
        public List<string> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add($"{logLevel}: {formatter(state, exception)} {exception?.Message}");
    }

    private static string SkipNull(string reason)
    {
        Assert.Skip(reason);
        return "";
    }
}
