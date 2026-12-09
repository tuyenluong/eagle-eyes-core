using System.Diagnostics;
using System.Text.RegularExpressions;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>
/// A real FFmpeg run under the supervisor produces one <c>recording_segments</c> row per closed segment,
/// written when the segment closes and not when it opens.
/// </summary>
public sealed class RecordingSegmentIndexLiveTests
{
    private const string CameraName = "cam-1";
    private const int FrameRate = 15;

    [Fact]
    public async Task A_real_ffmpeg_run_indexes_one_row_per_segment_written_on_close()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffmpeg = FindOnPath("ffmpeg");
        if (ffmpeg is null) return;
        var ct = TestContext.Current.CancellationToken;
        if (!Regex.IsMatch(await EncodersAsync(ffmpeg, ct), @"\slibx264\s")) return;
        // Frame counts are checked only when ffprobe is there; without it the rows carry none.
        var ffprobe = FindOnPath("ffprobe");

        var temp = Directory.CreateTempSubdirectory("eagleeyes-segindex-");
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
            var supervisor = new CameraRecordingSupervisor(
                options.Camera,
                new OsRecordingProcessLauncher(TimeProvider.System),
                ffmpeg,
                arguments,
                RestartBackoff.CreateDefault(),
                new DbRecordingGapSink(dbOptions, NullLogger<DbRecordingGapSink>.Instance),
                NullLogger<CameraRecordingSupervisor>.Instance,
                TimeProvider.System,
                environment: FfmpegRecordingArguments.ChildEnvironment,
                segments: new DbSegmentIndexWriter(
                    dbOptions,
                    NullLogger<DbSegmentIndexWriter>.Instance,
                    ffprobe is null
                        ? null
                        : new FfprobeSegmentFrameCounter(ffprobe, FfprobeSegmentFrameCounter.DefaultTimeout, NullLogger<FfprobeSegmentFrameCounter>.Instance)),
                segmentFolder: folder,
                pollInterval: TimeSpan.FromMilliseconds(500));

            try
            {
                supervisor.Start();

                // While recording: closed segments are indexed, the newest (still open) file is not.
                var wait = Stopwatch.StartNew();
                string? failure = "not checked";
                while (wait.Elapsed < TimeSpan.FromSeconds(30))
                {
                    await Task.Delay(250, ct);
                    // Rows first, then files: a file can only gain a row once a newer file exists.
                    await using var db = new EagleEyesDbContext(dbOptions);
                    var rows = await db.RecordingSegments.AsNoTracking().ToListAsync(ct);
                    var files = Directory.GetFiles(folder, "*.ts").Order(StringComparer.Ordinal).ToList();
                    if (files.Count < 3 || rows.Count < 2)
                    {
                        failure = $"{files.Count} files, {rows.Count} rows";
                        continue;
                    }

                    var newest = files[^1];
                    failure = rows.Any(r => r.Path == newest) ? $"newest file {newest} already has a row" : null;
                    if (failure is null) break;
                }

                Assert.Null(failure);
            }
            finally
            {
                await supervisor.StopAsync();
            }

            await using var final = new EagleEyesDbContext(dbOptions);
            var all = (await final.RecordingSegments.AsNoTracking().ToListAsync(ct)).OrderBy(r => r.StartedAt).ToList();
            var onDisk = Directory.GetFiles(folder, "*.ts").Order(StringComparer.Ordinal).ToList();

            Assert.True(onDisk.Count >= 3, $"expected at least 3 files, found {onDisk.Count}");

            // The stop can leave the newest file empty; it holds no video, so it has no row.
            var indexed = new FileInfo(onDisk[^1]).Length == 0 ? onDisk[..^1] : onDisk;
            Assert.DoesNotContain(all, r => !indexed.Contains(r.Path));
            Assert.Equal(indexed.Count, all.Count);
            foreach (var file in indexed)
            {
                var row = Assert.Single(all, r => r.Path == file);
                Assert.Equal(CameraName, row.CameraId);
                Assert.Equal(SegmentStartClock.Wall, row.StartClock);
                Assert.True(row.EndedAt > row.StartedAt);
                Assert.True(SegmentCloseDetector.TryParseStart(file, SegmentContainer.MpegTs, out var stamp));
                // The start is the file's creation time when that agrees with the stamp, else the stamp.
                Assert.InRange(row.StartedAt, stamp - SegmentCloseDetector.CreationSlack,
                    stamp + TimeSpan.FromSeconds(1) + SegmentCloseDetector.CreationSlack);
                Assert.Equal(new FileInfo(file).Length, row.SizeBytes);
            }

            // Starts come from the files' creation times (sub-second), so a non-final segment of a 2 s
            // keyframe interval reads as 2 s within a quarter second, and the starts bound the total.
            for (var i = 0; i < all.Count - 1; i++)
            {
                var duration = (all[i].EndedAt!.Value - all[i].StartedAt).TotalSeconds;
                Assert.InRange(duration, 1.75, 2.25);
            }
            var nonFinalSpan = (all[^1].StartedAt - all[0].StartedAt).TotalSeconds;
            Assert.InRange(nonFinalSpan, 2.0 * (all.Count - 1) - 0.25, 2.0 * (all.Count - 1) + 0.25);

            for (var i = 1; i < all.Count; i++)
            {
                var gap = (all[i].StartedAt - all[i - 1].EndedAt!.Value).Duration();
                Assert.True(gap <= TimeSpan.FromSeconds(0.5), $"gap of {gap} between segments {i - 1} and {i}");
            }

            if (ffprobe is null)
            {
                Assert.All(all, r => Assert.Null(r.FrameCount));
            }
            else
            {
                // The source runs at FrameRate, so a non-final segment holds about duration * FrameRate frames.
                for (var i = 0; i < all.Count - 1; i++)
                {
                    var expected = (all[i].EndedAt!.Value - all[i].StartedAt).TotalSeconds * FrameRate;
                    var frames = all[i].FrameCount;
                    Assert.NotNull(frames);
                    Assert.True(frames > 0, $"segment {i} has {frames} frames");
                    Assert.InRange((double)frames!.Value, expected * 0.75, expected * 1.25);
                }

                // A killed ffmpeg writes nothing of its newest file until its 32 KiB output buffer fills, so
                // that file is either empty (no row) or holds complete packets: every row has a count.
                Assert.All(all, r => Assert.NotNull(r.FrameCount));
            }

            Console.WriteLine("SEGINDEX rows=" + all.Count + " durations=" +
                string.Join(",", all.Select(r => (r.EndedAt!.Value - r.StartedAt).TotalSeconds.ToString("F2", System.Globalization.CultureInfo.InvariantCulture))) +
                " frames=" + string.Join(",", all.Select(r => r.FrameCount?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "null")) +
                " sizes=" + string.Join(",", onDisk.Select(f => new FileInfo(f).Length.ToString(System.Globalization.CultureInfo.InvariantCulture))));
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch (IOException) { }
        }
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
}
