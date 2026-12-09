using System.Diagnostics;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using EagleEyes.Service.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

/// <summary>
/// Retention against a real 64 MB macOS disk image: footage is written until the volume would overflow
/// and retention must keep it stable. macOS only; skips when hdiutil or ffmpeg is missing.
/// </summary>
public sealed class RetentionSmallVolumeLiveTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] Cameras = ["cam-1", "cam-2"];

    [Fact]
    public async Task Filling_a_small_volume_stabilises_under_the_high_water_mark_instead_of_failing()
    {
        if (!OperatingSystem.IsMacOS()) Assert.Skip("needs hdiutil (macOS)");
        var ffmpeg = FindOnPath("ffmpeg") ?? SkipNull("ffmpeg is not on PATH");
        var hdiutil = FindOnPath("hdiutil") ?? SkipNull("hdiutil is not on PATH");

        var work = Directory.CreateTempSubdirectory("eagleeyes-retvol-");
        var mount = Path.Combine(work.FullName, "mnt");
        var image = Path.Combine(work.FullName, "vol.dmg");
        var attached = false;
        try
        {
            Directory.CreateDirectory(mount);
            var volname = "ee" + Guid.NewGuid().ToString("N")[..8];
            await RunAsync(hdiutil, ["create", "-size", "64m", "-fs", "HFS+", "-volname", volname, image]);
            await RunAsync(hdiutil, ["attach", "-nobrowse", "-mountpoint", mount, image]);
            attached = true;

            // One real ffmpeg-encoded H.264 MPEG-TS clip, high bitrate so the volume fills quickly. Every
            // segment on the volume is a copy of it with its own name, indexed through the real writer.
            var template = Path.Combine(work.FullName, "template.ts");
            await RunAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", "testsrc2=size=640x480:rate=15", "-t", "2",
                "-c:v", "libx264", "-b:v", "8M", "-minrate", "8M", "-maxrate", "8M", "-bufsize", "2M", "-f", "mpegts", template]);
            var segmentBytes = new FileInfo(template).Length;
            Assert.True(segmentBytes > 500_000, $"template segment is only {segmentBytes} bytes");

            var segmentRoot = Path.Combine(mount, "segments");
            foreach (var cam in Cameras) Directory.CreateDirectory(Path.Combine(segmentRoot, cam));

            var dbOptions = EagleEyesDb.Options(Path.Combine(work.FullName, "vms.db"));
            await using (var db = new EagleEyesDbContext(dbOptions))
            {
                await db.Database.MigrateAsync(Ct);
                db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
                foreach (var cam in Cameras)
                    db.Cameras.Add(new Data.Camera { CameraId = cam, SiteId = "site-test", Name = cam, CreatedAt = DateTimeOffset.UtcNow });
                await db.SaveChangesAsync(Ct);
            }

            var store = new DbRetentionSegmentStore(dbOptions);
            var writer = new DbSegmentIndexWriter(dbOptions, NullLogger<DbSegmentIndexWriter>.Instance);
            var volume = new DriveVolumeInfo();
            // Constraint: retention must act before a write can hit disk-full, so the high-water mark leaves
            // more headroom than one tick of writing (two segments, about 4 percent of 64 MB).
            var opts = new RetentionOptions { Enabled = true, MaxAgeHours = 168, HighWaterPercent = 50, LowWaterPercent = 30 };
            var pass = new RetentionPass(store, volume, Options.Create(new RecordingOptionsRoot { OutputRoot = segmentRoot }),
                Options.Create(opts), NullLogger<RetentionPass>.Instance);

            var trajectory = new List<string>();
            var deleted = 0;
            var peakBeforePass = 0.0;
            var baseTime = DateTimeOffset.UtcNow.AddHours(-1);
            var sw = Stopwatch.StartNew();
            const int ticks = 90;
            for (var tick = 0; tick < ticks; tick++)
            {
                foreach (var cam in Cameras)
                {
                    var start = baseTime.AddSeconds(tick * 2);
                    var path = Path.Combine(segmentRoot, cam, $"{start:yyyyMMddTHHmmss}Z.ts");
                    File.Copy(template, path); // throws IOException on disk-full: that fails the test
                    Assert.True(await writer.RecordClosedAsync(new CameraId(cam), new ClosedSegment(path, start, start.AddSeconds(2)), Ct));
                }

                var before = UsedPercent(volume, segmentRoot);
                peakBeforePass = Math.Max(peakBeforePass, before);
                var result = await pass.RunOnceAsync(DateTimeOffset.UtcNow, Ct);
                deleted += result.DeletedByVolume + result.DeletedByAge;
                var after = UsedPercent(volume, segmentRoot);
                trajectory.Add(FormattableString.Invariant($"{before:F1}->{after:F1}"));

                Assert.True(after <= opts.HighWaterPercent, $"tick {tick}: used {after:F1}% after the pass, above high-water {opts.HighWaterPercent}%");
                Assert.Equal(0, result.Failures);
            }

            // Printed so the trajectory is visible in the test output.
            Console.WriteLine(FormattableString.Invariant($"retention trajectory (used% before->after each pass): {string.Join(' ', trajectory)}; deleted {deleted}; peak before pass {peakBeforePass:F1}%; {sw.Elapsed.TotalSeconds:F1}s"));
            Assert.True(deleted > 0, "retention never had to delete: the test did not fill the volume");

            // Rows and files agree both ways, and each camera's newest segment survives.
            var rows = await store.LoadAsync(Ct);
            foreach (var row in rows) Assert.True(File.Exists(row.Path), $"row {row.Id} has no file {row.Path}");
            var rowPaths = rows.Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
            var files = Directory.EnumerateFiles(segmentRoot, "*.ts", SearchOption.AllDirectories).ToList();
            foreach (var file in files) Assert.Contains(file, rowPaths); // a deleted file leaves no row, a row-less file does not linger
            Assert.Equal(files.Count, rows.Count);
            foreach (var cam in Cameras)
            {
                var expectedNewest = baseTime.AddSeconds((ticks - 1) * 2);
                Assert.Contains(rows, r => r.CameraId == cam && r.StartedAt == expectedNewest);
            }
        }
        finally
        {
            if (attached)
            {
                await RunQuietAsync(hdiutil, ["detach", "-force", mount]);
            }

            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { work.Delete(true); } catch (IOException) { }
        }
    }

    private static double UsedPercent(DriveVolumeInfo volume, string dir)
    {
        var s = volume.Read(dir);
        return 100.0 * (s.TotalBytes - s.FreeBytes) / s.TotalBytes;
    }

    private static string SkipNull(string reason)
    {
        Assert.Skip(reason);
        return "";
    }

    private static async Task RunAsync(string exe, string[] args)
    {
        var (code, output) = await StartAsync(exe, args);
        Assert.True(code == 0, $"{Path.GetFileName(exe)} {string.Join(' ', args)} exited {code}: {output}");
    }

    private static async Task RunQuietAsync(string exe, string[] args)
    {
        try { await StartAsync(exe, args); } catch (Exception) { /* cleanup must not mask the test result */ }
    }

    private static async Task<(int Code, string Output)> StartAsync(string exe, string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        var stdout = p.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = p.StandardError.ReadToEndAsync(CancellationToken.None);
        await p.WaitForExitAsync(CancellationToken.None);
        return (p.ExitCode, await stdout + await stderr);
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);
}
