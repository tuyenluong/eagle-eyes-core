using System.Diagnostics;
using System.Text.RegularExpressions;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>
/// A real FFmpeg child killed from outside is restarted after the backoff, and the outage lands in a
/// real migrated SQLite database as one gap.
/// </summary>
public sealed class RecordingKillGapLiveTests
{
    private const string CameraName = "cam-1";
    private static readonly TimeSpan StoredSlack = TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task Killing_a_real_ffmpeg_child_restarts_it_and_writes_one_process_exited_gap()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffmpeg = FindOnPath("ffmpeg");
        if (ffmpeg is null) return;
        var ct = TestContext.Current.CancellationToken;
        if (!Regex.IsMatch(await EncodersAsync(ffmpeg, ct), @"\slibx264\s")) return;

        var temp = Directory.CreateTempSubdirectory("eagleeyes-killgap-");
        try
        {
            var dbOptions = EagleEyesDb.Options(Path.Combine(temp.FullName, "vms.db"));
            await using (var db = new EagleEyesDbContext(dbOptions))
            {
                await db.Database.MigrateAsync(ct);
                db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
                db.Cameras.Add(new Data.Camera { CameraId = CameraName, SiteId = "site-test", Name = CameraName, CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(ct);
            }

            var options = new FfmpegRecordingOptions(new CameraId(CameraName), "rtsp://unused/stream", temp.FullName)
            {
                SegmentLength = TimeSpan.FromSeconds(2),
            };
            var folder = FfmpegRecordingArguments.CameraDirectory(options);
            Directory.CreateDirectory(folder);

            // -re makes the endless test source run in real time, as a camera does. The recorder copies
            // the stream, so the source is encoded here with a keyframe every 2 s (the segment muxer cuts
            // only at keyframes); the segment muxer options are the built ones.
            var output = FfmpegRecordingArguments.OutputArguments(options).ToList();
            var copy = output.IndexOf("-c");
            output.RemoveRange(copy, 2);
            output.InsertRange(copy,
            [
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-force_key_frames", "expr:gte(t,n_forced*2)",
            ]);
            var arguments = FfmpegRecordingArguments.Build(
                options, ["-re", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=15"]);
            arguments = [.. arguments.Take(arguments.Count - FfmpegRecordingArguments.OutputArguments(options).Count), .. output];
            var launcher = new PidRecordingLauncher(new OsRecordingProcessLauncher(TimeProvider.System));
            var supervisor = new CameraRecordingSupervisor(
                options.Camera,
                launcher,
                ffmpeg,
                arguments,
                RestartBackoff.CreateDefault(),
                new DbRecordingGapSink(dbOptions, NullLogger<DbRecordingGapSink>.Instance),
                NullLogger<CameraRecordingSupervisor>.Instance,
                TimeProvider.System,
                environment: FfmpegRecordingArguments.ChildEnvironment,
                segments: new DbSegmentIndexWriter(dbOptions, NullLogger<DbSegmentIndexWriter>.Instance),
                segmentFolder: folder,
                pollInterval: TimeSpan.FromMilliseconds(500));

            int secondPid;
            Data.RecordingGap killGap;
            try
            {
                supervisor.Start();
                var firstPid = await WaitForAsync(() => launcher.Pids.Count >= 1 ? launcher.Pids[0] : (int?)null, ct);
                // Let ffmpeg close its first segment so this is a crash of a recording process with video
                // on disk; the file it is writing when killed is often still empty.
                await WaitForAsync(() => Directory.GetFiles(folder, "*.ts").Length >= 2 ? true : (bool?)null, ct);

                Process.GetProcessById(firstPid).Kill();

                secondPid = await WaitForAsync(() => launcher.Pids.Count >= 2 ? launcher.Pids[1] : (int?)null, ct);
                Assert.NotEqual(firstPid, secondPid);
                Assert.Equal(2, launcher.Pids.Count);

                var gaps = await WaitForAsync(async () =>
                {
                    await using var db = new EagleEyesDbContext(dbOptions);
                    var rows = await db.RecordingGaps.AsNoTracking().Where(g => g.CameraId == CameraName).ToListAsync(ct);
                    return rows.Count > 0 ? rows : null;
                }, ct);

                var gap = Assert.Single(gaps);
                Assert.Equal(GapReason.ProcessExited, gap.Reason);
                Assert.True(gap.EndedAt > gap.StartedAt);
                var span = gap.EndedAt - gap.StartedAt;
                Assert.InRange(span, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(10));
                killGap = gap;
            }
            finally
            {
                await supervisor.StopAsync();
            }

            Assert.True(IsGone(secondPid), "the restarted ffmpeg must not outlive the supervisor");

            // A file the kill left empty holds no video, so it has no row, and the outage starts where
            // the last indexed video of the killed child ends.
            await using (var db = new EagleEyesDbContext(dbOptions))
            {
                var rows = await db.RecordingSegments.AsNoTracking().Where(r => r.CameraId == CameraName).ToListAsync(ct);
                Assert.All(rows, r => Assert.True(new FileInfo(r.Path).Length > 0, $"row for empty file {r.Path}"));
                var before = rows.Where(r => r.StartedAt < killGap.StartedAt).ToList();
                Assert.NotEmpty(before);
                var lastEnd = before.Max(r => r.EndedAt!.Value);
                Assert.InRange(killGap.StartedAt, lastEnd - StoredSlack, lastEnd + StoredSlack);
            }
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static bool IsGone(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return p.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static Task<T> WaitForAsync<T>(Func<T?> probe, CancellationToken ct) where T : struct =>
        WaitForAsync(() => Task.FromResult(probe()), ct);

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> probe, CancellationToken ct) where T : struct
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (await probe() is { } value) return value;
            await Task.Delay(50, ct);
        }

        throw new TimeoutException("Condition not reached within 20 s.");
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> probe, CancellationToken ct) where T : class
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(20))
        {
            if (await probe() is { } value) return value;
            await Task.Delay(50, ct);
        }

        throw new TimeoutException("Condition not reached within 20 s.");
    }

    private static async Task<string> EncodersAsync(string ffmpeg, CancellationToken ct)
    {
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardOutput = true };
        info.ArgumentList.Add("-hide_banner");
        info.ArgumentList.Add("-encoders");
        using var process = Process.Start(info)!;
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return output;
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);

    /// <summary>Delegates to the real launcher and remembers each child's pid in start order.</summary>
    private sealed class PidRecordingLauncher(IRecordingProcessLauncher inner) : IRecordingProcessLauncher
    {
        private readonly Lock _gate = new();
        private readonly List<int> _pids = [];

        public IReadOnlyList<int> Pids
        {
            get { lock (_gate) return [.. _pids]; }
        }

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments) =>
            Track(inner.Start(camera, fileName, arguments));

        public IRecordingProcess Start(
            CameraId camera, string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment) =>
            Track(inner.Start(camera, fileName, arguments, environment));

        private IRecordingProcess Track(IRecordingProcess process)
        {
            if (process.ProcessId is { } pid) lock (_gate) _pids.Add(pid);
            return process;
        }
    }
}
