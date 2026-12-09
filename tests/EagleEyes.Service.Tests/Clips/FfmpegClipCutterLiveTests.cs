using System.Diagnostics;
using System.Globalization;
using EagleEyes.Service.Clips;

namespace EagleEyes.Service.Tests.Clips;

/// <summary>Real ffmpeg: records short H.264 segments, then cuts clips with stream copy.</summary>
public sealed class FfmpegClipCutterLiveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-clipcut-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
    private const int Fps = 10;

    public void Dispose()
    {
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
    public async Task Cuts_inside_one_segment_and_across_two_segments()
    {
        var ffmpeg = Find("ffmpeg");
        var ffprobe = Find("ffprobe");
        if (ffmpeg is null || ffprobe is null) return;
        if (!(await Run(ffmpeg, "-hide_banner", "-encoders")).Contains("libx264", StringComparison.Ordinal)) return;

        Directory.CreateDirectory(_dir);
        // 3 segments of 3 s, keyframe every 1 s, as the segment muxer writes them.
        await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc=size=160x120:rate={Fps}:duration=9",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "segment", "-segment_format", "mpegts", "-segment_time", "3", "-reset_timestamps", "1",
            Path.Combine(_dir, "seg%d.ts"));
        var segs = Enumerable.Range(0, 3).Select(i => new ClipSegment(Path.Combine(_dir, $"seg{i}.ts"), T0.AddSeconds(3 * i), T0.AddSeconds(3 * i + 3))).ToList();
        Assert.All(segs, s => Assert.True(File.Exists(s.Path)));
        var cutter = new FfmpegClipCutter(ffmpeg, ffprobe);
        var tolerance = 1.0 + 1.0 / Fps;

        // (a) inside one segment: window 4.3 s to 5.7 s, requested 1.4 s.
        var a = ClipPlanner.Plan(segs, T0.AddSeconds(5), TimeSpan.FromSeconds(0.7), TimeSpan.FromSeconds(0.7), File.Exists);
        Assert.Single(a.Entries!);
        var ca = await cutter.CutAsync(a.Entries!, Path.Combine(_dir, "a.mp4"), Ct);
        Assert.True(File.Exists(ca.Path));
        Assert.InRange(ca.Duration.TotalSeconds, 1.4 - 0.001, 1.4 + tolerance);
        Assert.Equal(T0.AddSeconds(4), ca.StoredStart);
        Assert.InRange((a.WindowStart - ca.StoredStart).TotalSeconds, -0.001, tolerance);
        Console.WriteLine($"LIVE a: requested start {a.WindowStart:O} stored {ca.StoredStart:O} requested 1.4s duration {ca.Duration.TotalSeconds:F3}s");

        // (b) across seg0 and seg1: window 1.5 s to 4.5 s, requested 3 s, 1.5 s remain in seg0 after the in point.
        var b = ClipPlanner.Plan(segs, T0.AddSeconds(3), TimeSpan.FromSeconds(1.5), TimeSpan.FromSeconds(1.5), File.Exists);
        Assert.Equal(2, b.Entries!.Count);
        var cb = await cutter.CutAsync(b.Entries!, Path.Combine(_dir, "b.mp4"), Ct);
        Assert.True(File.Exists(cb.Path));
        Assert.InRange(cb.Duration.TotalSeconds, 3.0 - 0.001, 3.0 + tolerance);
        Assert.Equal(T0.AddSeconds(1), cb.StoredStart);
        Assert.True(cb.Duration.TotalSeconds > 1.5 + 0.5, "must contain frames of the second file");
        Assert.InRange((b.WindowStart - cb.StoredStart).TotalSeconds, -0.001, tolerance);
        Console.WriteLine($"LIVE b: requested start {b.WindowStart:O} stored {cb.StoredStart:O} requested 3.0s duration {cb.Duration.TotalSeconds:F3}s");
        var frames = await Run(ffprobe, "-v", "error", "-select_streams", "v:0", "-count_packets", "-show_entries", "stream=nb_read_packets", "-of", "csv=p=0", cb.Path);
        Assert.True(int.Parse(frames.Trim(), CultureInfo.InvariantCulture) > 1.5 * Fps + 5);

        var jpg = Path.Combine(_dir, "snap.jpg");
        await cutter.ExtractSnapshotAsync(segs[1].Path, TimeSpan.FromSeconds(1.5), jpg, Ct);
        var head = (await File.ReadAllBytesAsync(jpg, Ct)).Take(3).ToArray();
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0xFF }, head);
    }
}
