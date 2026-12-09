using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>
/// After the service dies while a real FFmpeg is writing, the next run indexes every segment file the
/// dead run left behind and records the outage as one <see cref="GapReason.ServiceDown"/> gap. A leftover
/// the killed FFmpeg had opened but not written (0 bytes) gets no row.
/// </summary>
public sealed class RecordingStartupSweepLiveTests
{
    private const string CameraName = "cam-1";
    private const int FrameRate = 15;

    // Database times keep microseconds; file and process times keep 100 ns ticks.
    private static readonly TimeSpan StoredSlack = TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task A_new_run_indexes_the_leftovers_of_a_crashed_run_and_records_one_service_down_gap()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffmpeg = FindOnPath("ffmpeg");
        if (ffmpeg is null) return;
        var ct = TestContext.Current.CancellationToken;
        if (!Regex.IsMatch(await EncodersAsync(ffmpeg, ct), @"\slibx264\s")) return;
        var ffprobe = FindOnPath("ffprobe");

        var temp = Directory.CreateTempSubdirectory("eagleeyes-sweep-");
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

            // The recorder copies the stream, so the test source is encoded here with a keyframe every 2 s
            // (the segment muxer cuts only at keyframes). The segment muxer options are the built ones.
            var output = FfmpegRecordingArguments.OutputArguments(options).ToList();
            var copy = output.IndexOf("-c");
            output.RemoveRange(copy, 2);
            output.InsertRange(copy,
            [
                "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
                "-force_key_frames", "expr:gte(t,n_forced*2)",
            ]);
            var arguments = FfmpegRecordingArguments.Build(
                options, ["-re", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=" + FrameRate]);
            arguments = [.. arguments.Take(arguments.Count - FfmpegRecordingArguments.OutputArguments(options).Count), .. output];

            DbSegmentIndexWriter NewWriter() => new(
                dbOptions,
                NullLogger<DbSegmentIndexWriter>.Instance,
                ffprobe is null
                    ? null
                    : new FfprobeSegmentFrameCounter(ffprobe, FfprobeSegmentFrameCounter.DefaultTimeout, NullLogger<FfprobeSegmentFrameCounter>.Instance));

            // Run 1 is the service that dies. Once the service is down, nothing it would still do reaches
            // the database or starts a process: the writer, the gap sink and the launcher all refuse.
            var serviceDown = new ServiceDown();
            var launcher1 = new TrackingLauncher(new OsRecordingProcessLauncher(TimeProvider.System), serviceDown);
            var run1 = new CameraRecordingSupervisor(
                options.Camera,
                launcher1,
                ffmpeg,
                arguments,
                RestartBackoff.CreateDefault(),
                new DownableGapSink(new DbRecordingGapSink(dbOptions, NullLogger<DbRecordingGapSink>.Instance), serviceDown),
                NullLogger<CameraRecordingSupervisor>.Instance,
                TimeProvider.System,
                environment: FfmpegRecordingArguments.ChildEnvironment,
                segments: new DownableSegmentWriter(NewWriter(), serviceDown),
                segmentFolder: folder,
                pollInterval: TimeSpan.FromMilliseconds(500));

            var launcher2 = new TrackingLauncher(new OsRecordingProcessLauncher(TimeProvider.System), null);
            var run2 = new CameraRecordingSupervisor(
                options.Camera,
                launcher2,
                ffmpeg,
                arguments,
                RestartBackoff.CreateDefault(),
                new DbRecordingGapSink(dbOptions, NullLogger<DbRecordingGapSink>.Instance),
                NullLogger<CameraRecordingSupervisor>.Instance,
                TimeProvider.System,
                environment: FfmpegRecordingArguments.ChildEnvironment,
                segments: NewWriter(),
                segmentFolder: folder,
                pollInterval: TimeSpan.FromMilliseconds(500));

            List<string> leftovers;
            List<string> emptyLeftovers;
            List<string> filledLeftovers;
            DateTimeOffset newestWritten;
            int rowsBeforeRun2;
            (int Pid, DateTimeOffset Started) child2;
            try
            {
                run1.Start();

                // Recording normally: at least 3 files, older ones indexed.
                await WaitForAsync(async () =>
                {
                    var rows = await SegmentRowsAsync(dbOptions, ct);
                    return Directory.GetFiles(folder, "*.ts").Length >= 3 && rows.Count >= 2 ? (bool?)true : null;
                }, ct);

                // The service dies. Its FFmpeg child is orphaned and keeps writing segments nobody indexes.
                serviceDown.Set();
                var filesAtCrash = Directory.GetFiles(folder, "*.ts").Length;
                await WaitForAsync(() => Directory.GetFiles(folder, "*.ts").Length >= filesAtCrash + 2 ? (bool?)true : null, ct);

                // The orphan is killed from outside (SIGKILL) about half way through a 2 s segment.
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                var child1 = Assert.Single(launcher1.Children);
                using (var orphan = Process.GetProcessById(child1.Pid))
                {
                    orphan.Kill();
                    await orphan.WaitForExitAsync(ct);
                }

                leftovers = Directory.GetFiles(folder, "*.ts").Order(StringComparer.Ordinal).ToList();
                emptyLeftovers = leftovers.Where(f => new FileInfo(f).Length == 0).ToList();
                filledLeftovers = leftovers.Except(emptyLeftovers).ToList();
                Assert.True(filledLeftovers.Count >= 2, $"{filledLeftovers.Count} of {leftovers.Count} leftovers hold data");
                newestWritten = new DateTimeOffset(File.GetLastWriteTimeUtc(filledLeftovers[^1]), TimeSpan.Zero);
                var before = await SegmentRowsAsync(dbOptions, ct);
                rowsBeforeRun2 = before.Count;
                var unindexed = leftovers.Where(f => before.All(r => r.Path != f)).ToList();
                Assert.Contains(leftovers[^1], unindexed);
                Assert.True(unindexed.Count >= 2, $"{unindexed.Count} of {leftovers.Count} leftovers lack a row");
                Assert.Empty(await GapRowsAsync(dbOptions, ct));
                var newestCreated = File.GetCreationTimeUtc(leftovers[^1]);
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"SWEEP run1 files={leftovers.Count} empty={emptyLeftovers.Count} rows={before.Count} unindexed={unindexed.Count} " +
                    $"newestBytes={new FileInfo(leftovers[^1]).Length} " +
                    $"newestLastWrite-created={(newestWritten.UtcDateTime - newestCreated).TotalSeconds:F3}s"));

                // The next run starts on the same folder and database.
                run2.Start();
                child2 = await WaitForAsync(() => launcher2.Children.Count >= 1 ? launcher2.Children[0] : ((int, DateTimeOffset)?)null, ct);

                // Run 2 records normally: one of its own files gets a row.
                await WaitForAsync(async () =>
                {
                    var rows = await SegmentRowsAsync(dbOptions, ct);
                    return rows.Any(r => !leftovers.Contains(r.Path)) ? (bool?)true : null;
                }, ct);
            }
            finally
            {
                await run2.StopAsync();
                await run1.StopAsync();
            }

            Assert.True(IsGone(child2.Pid), "the run-2 ffmpeg must not outlive its supervisor");
            Assert.Single(launcher1.Children);
            Assert.Single(launcher2.Children);

            var all = (await SegmentRowsAsync(dbOptions, ct)).OrderBy(r => r.StartedAt).ToList();
            var gaps = await GapRowsAsync(dbOptions, ct);

            // An empty leftover has no row. Every other leftover has exactly one; they chain without
            // overlap, and the newest of them ends when it was last written.
            foreach (var file in emptyLeftovers) Assert.DoesNotContain(all, r => r.Path == file);
            foreach (var file in filledLeftovers) Assert.Single(all, r => r.Path == file);
            var left = filledLeftovers.Select(f => all.Single(r => r.Path == f)).ToList();
            for (var i = 0; i < left.Count; i++)
            {
                Assert.True(left[i].EndedAt > left[i].StartedAt, $"leftover {i} does not end after it starts");
                if (i == 0) continue;
                var previousEnd = left[i - 1].EndedAt!.Value;
                Assert.True(left[i].StartedAt >= previousEnd - StoredSlack,
                    $"leftover {i} starts {left[i].StartedAt:O}, before leftover {i - 1} ends {previousEnd:O}");
                var seam = left[i].StartedAt - previousEnd;
                Assert.True(seam <= TimeSpan.FromSeconds(0.5), $"seam of {seam} between leftovers {i - 1} and {i}");
            }
            var newestRow = left[^1];
            var newestSeam = newestRow.StartedAt - left[^2].EndedAt!.Value;
            Assert.InRange(newestRow.EndedAt!.Value, newestWritten - StoredSlack, newestWritten + StoredSlack);

            // One outage, from the moment the dead run stopped writing data to the moment run 2's child started.
            var gap = Assert.Single(gaps);
            Assert.Equal(GapReason.ServiceDown, gap.Reason);
            Assert.InRange(gap.StartedAt, newestWritten - StoredSlack, newestWritten + StoredSlack);
            Assert.True(gap.EndedAt >= child2.Started - StoredSlack, $"gap ends {gap.EndedAt:O}, run-2 child started {child2.Started:O}");
            Assert.True(gap.EndedAt > gap.StartedAt);

            // Run 2's own files are all indexed once, after the leftovers.
            var onDisk = Directory.GetFiles(folder, "*.ts").Order(StringComparer.Ordinal).ToList();
            var fresh = onDisk.Except(leftovers).ToList();
            Assert.NotEmpty(fresh);

            // The stop can leave run 2's newest file empty; it holds no video, so it has no row.
            var emptyLast = new FileInfo(fresh[^1]).Length == 0 ? fresh[^1] : null;
            if (emptyLast is not null)
            {
                Assert.DoesNotContain(all, r => r.Path == emptyLast);
                fresh.RemoveAt(fresh.Count - 1);
            }

            Assert.Equal(onDisk.Count - emptyLeftovers.Count - (emptyLast is null ? 0 : 1), all.Count);
            foreach (var file in fresh)
            {
                var row = Assert.Single(all, r => r.Path == file);
                Assert.True(row.StartedAt >= gap.EndedAt - TimeSpan.FromSeconds(0.5), $"run-2 segment {file} starts inside the outage");
            }

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"SWEEP leftovers={leftovers.Count} empty={emptyLeftovers.Count} emptyIsNewest={(emptyLeftovers.Contains(leftovers[^1]) ? "yes" : "no")} " +
                $"indexedBeforeRun2={rowsBeforeRun2} rows={all.Count} fresh={fresh.Count} " +
                $"newestEnd-lastWrite={(newestRow.EndedAt!.Value - newestWritten).TotalMilliseconds:F3}ms " +
                $"gap={gap.StartedAt:O}..{gap.EndedAt:O} span={(gap.EndedAt - gap.StartedAt).TotalSeconds:F3}s " +
                $"gapEnd-child2Start={(gap.EndedAt - child2.Started).TotalMilliseconds:F3}ms " +
                $"newestSeam={newestSeam.TotalSeconds:F3}s newestBytes={newestRow.SizeBytes} " +
                $"newestFrames={newestRow.FrameCount?.ToString(CultureInfo.InvariantCulture) ?? "null"} " +
                $"newestDuration={(newestRow.EndedAt!.Value - newestRow.StartedAt).TotalSeconds:F2}s ffprobe={(ffprobe is null ? "absent" : "present")}"));
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<List<RecordingSegment>> SegmentRowsAsync(DbContextOptions<EagleEyesDbContext> dbOptions, CancellationToken ct)
    {
        await using var db = new EagleEyesDbContext(dbOptions);
        return await db.RecordingSegments.AsNoTracking().Where(r => r.CameraId == CameraName).ToListAsync(ct);
    }

    private static async Task<List<Data.RecordingGap>> GapRowsAsync(DbContextOptions<EagleEyesDbContext> dbOptions, CancellationToken ct)
    {
        await using var db = new EagleEyesDbContext(dbOptions);
        return await db.RecordingGaps.AsNoTracking().Where(g => g.CameraId == CameraName).ToListAsync(ct);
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
        while (deadline.Elapsed < TimeSpan.FromSeconds(30))
        {
            if (await probe() is { } value) return value;
            await Task.Delay(50, ct);
        }

        throw new TimeoutException("Condition not reached within 30 s.");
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

    /// <summary>Set once the service has died; everything run 1 does afterwards is lost.</summary>
    private sealed class ServiceDown
    {
        private volatile bool _down;

        public bool IsDown => _down;

        public void Set() => _down = true;
    }

    /// <summary>Indexes segments until the service is down, then writes nothing.</summary>
    private sealed class DownableSegmentWriter(ISegmentIndexWriter inner, ServiceDown down) : ISegmentIndexWriter
    {
        public Task<bool> RecordClosedAsync(CameraId camera, ClosedSegment segment, CancellationToken cancellationToken) =>
            down.IsDown ? Task.FromResult(false) : inner.RecordClosedAsync(camera, segment, cancellationToken);
    }

    /// <summary>Records gaps until the service is down, then writes nothing.</summary>
    private sealed class DownableGapSink(IRecordingGapSink inner, ServiceDown down) : IRecordingGapSink
    {
        public Task RecordAsync(
            CameraId camera, DateTimeOffset start, DateTimeOffset end, GapReason reason, string? detail, CancellationToken cancellationToken) =>
            down.IsDown ? Task.CompletedTask : inner.RecordAsync(camera, start, end, reason, detail, cancellationToken);
    }

    /// <summary>
    /// Delegates to the real launcher and remembers each child's pid and start time in start order.
    /// Refuses to start a child once the service is down.
    /// </summary>
    private sealed class TrackingLauncher(IRecordingProcessLauncher inner, ServiceDown? down) : IRecordingProcessLauncher
    {
        private readonly Lock _gate = new();
        private readonly List<(int Pid, DateTimeOffset Started)> _children = [];

        public IReadOnlyList<(int Pid, DateTimeOffset Started)> Children
        {
            get { lock (_gate) return [.. _children]; }
        }

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments)
        {
            ThrowIfDown();
            return Track(inner.Start(camera, fileName, arguments));
        }

        public IRecordingProcess Start(
            CameraId camera, string fileName, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string> environment)
        {
            ThrowIfDown();
            return Track(inner.Start(camera, fileName, arguments, environment));
        }

        private void ThrowIfDown()
        {
            if (down?.IsDown == true) throw new InvalidOperationException("The service is down.");
        }

        private IRecordingProcess Track(IRecordingProcess process)
        {
            if (process.ProcessId is { } pid) lock (_gate) _children.Add((pid, process.StartedUtc));
            return process;
        }
    }
}
