using System.Diagnostics;
using EagleEyes.Data;
using EagleEyes.Service.Clips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Clips;

/// <summary>Real ffmpeg and real SQLite: an event row goes to a clip_ref whose object is in the store.</summary>
public sealed class ClipExtractionLiveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-cliplive-" + Guid.NewGuid().ToString("N")[..8]);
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

    [Fact]
    public async Task Event_row_gets_a_clip_ref_whose_object_exists_in_the_store()
    {
        var ffmpeg = Find("ffmpeg");
        var ffprobe = Find("ffprobe");
        if (ffmpeg is null || ffprobe is null) return;
        if (!(await Run(ffmpeg, "-hide_banner", "-encoders")).Contains("libx264", StringComparison.Ordinal)) return;

        Directory.CreateDirectory(_dir);
        await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=160x120:rate=10:duration=9",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "segment", "-segment_format", "mpegts", "-segment_time", "3", "-reset_timestamps", "1", Path.Combine(_dir, "seg%d.ts"));

        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        long eventRowId;
        await using (var db = new EagleEyesDbContext(options))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Camera { CameraId = "cam-1", SiteId = "site-test", Name = "cam-1", CreatedAt = DateTimeOffset.UtcNow });
            for (var i = 0; i < 3; i++)
                db.RecordingSegments.Add(new RecordingSegment { CameraId = "cam-1", Path = Path.Combine(_dir, $"seg{i}.ts"), StartedAt = T0.AddSeconds(3 * i), EndedAt = T0.AddSeconds(3 * i + 3) });
            var row = new Event
            {
                EventId = "evt-live-1", CameraId = "cam-1", ModuleIdVersion = "mod@1", EventClass = "person",
                TsUtc = T0.AddSeconds(4.5), Confidence = 0.9, SchemaVersion = 1, ReceivedAt = DateTimeOffset.UtcNow,
            };
            db.Events.Add(row);
            await db.SaveChangesAsync(Ct);
            eventRowId = row.Id;
        }

        var store = new FilesystemObjectStore(Path.Combine(_dir, "store"));
        var worker = new ClipExtractionWorker(
            new ClipExtractionQueue(4, NullLogger<ClipExtractionQueue>.Instance),
            new DbClipEventStore(options),
            new FfmpegClipMaker(new FfmpegClipCutter(ffmpeg, ffprobe)),
            store,
            Options.Create(new ClipExtractionOptions { Enabled = true, PreSeconds = 2, PostSeconds = 2, RetryDelaySeconds = 0 }),
            TimeProvider.System,
            NullLogger<ClipExtractionWorker>.Instance);

        Assert.True(await worker.ProcessAsync(new ClipExtractionRequest(eventRowId, "cam-1", T0.AddSeconds(4.5)), Ct));

        await using var check = new EagleEyesDbContext(options);
        var clipRef = (await check.Events.SingleAsync(e => e.Id == eventRowId, Ct)).ClipRef;
        Assert.Equal($"cam-1/{eventRowId}/clip.mp4", clipRef);
        await using var clip = await store.OpenReadAsync(clipRef!, Ct);
        Assert.NotNull(clip);
        Assert.True(clip!.Length > 1000);
        await using var snap = await store.OpenReadAsync($"cam-1/{eventRowId}/snapshot.jpg", Ct);
        Assert.NotNull(snap);
        var head = new byte[3];
        await snap!.ReadExactlyAsync(head, Ct);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, head);
        Console.WriteLine($"LIVE clip_ref {clipRef} bytes {clip.Length}");
    }
}
