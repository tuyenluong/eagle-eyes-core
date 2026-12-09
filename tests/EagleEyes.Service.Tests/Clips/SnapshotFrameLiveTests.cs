using System.Diagnostics;
using EagleEyes.Service.Clips;

namespace EagleEyes.Service.Tests.Clips;

/// <summary>Real ffmpeg: the snapshot is the frame at the event time, not a neighbour.</summary>
public sealed class SnapshotFrameLiveTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-snapframe-" + Guid.NewGuid().ToString("N")[..8]);
    private const int Fps = 10;
    private const int SegmentFrames = 30;
    private const int Width = 160, Height = 120;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static string? Find(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);

    private static async Task<byte[]> Run(string exe, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var p = Process.Start(info)!;
        p.StandardInput.Close();
        var err = p.StandardError.ReadToEndAsync(Ct);
        using var ms = new MemoryStream();
        await p.StandardOutput.BaseStream.CopyToAsync(ms, Ct);
        await p.WaitForExitAsync(Ct);
        Assert.True(p.ExitCode == 0, await err);
        return ms.ToArray();
    }

    private static Task<byte[]> Gray(string ffmpeg, string input, params string[] extra) =>
        Run(ffmpeg, [.. new[] { "-hide_banner", "-loglevel", "error", "-i", input }, .. extra, "-pix_fmt", "gray", "-f", "rawvideo", "-"]);

    private static double MeanAbsDiff(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    [Theory]
    [InlineData(0, 15)] // 1.5 s into the first segment, half a second after a keyframe
    [InlineData(1, 17)] // 1.7 s into the second segment, not on a keyframe
    [InlineData(1, 5)]
    public async Task Snapshot_is_the_frame_at_the_event_time_and_not_a_neighbour(int segment, int frameInSegment)
    {
        var ffmpeg = Find("ffmpeg");
        if (ffmpeg is null) return;
        var encoders = System.Text.Encoding.UTF8.GetString(await Run(ffmpeg, "-hide_banner", "-encoders"));
        var filters = System.Text.Encoding.UTF8.GetString(await Run(ffmpeg, "-hide_banner", "-filters"));
        if (!encoders.Contains("libx264", StringComparison.Ordinal) || !filters.Contains(" geq ", StringComparison.Ordinal)) return;

        Directory.CreateDirectory(_dir);
        // Every frame is a different brightness, so a neighbour is far from the right frame.
        var wrote = await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi",
            "-i", $"nullsrc=size={Width}x{Height}:rate={Fps}:duration=9,geq=lum='mod(N*37+X,256)':cb=128:cr=128",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-crf", "10", "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "segment", "-segment_format", "mpegts", "-segment_time", "3", "-reset_timestamps", "1", Path.Combine(_dir, "seg%d.ts"));
        Assert.Empty(wrote);

        var segmentPath = Path.Combine(_dir, $"seg{segment}.ts");
        var frameSize = Width * Height;
        var all = await Gray(ffmpeg, segmentPath);
        Assert.Equal(SegmentFrames * frameSize, all.Length);
        byte[] Frame(int i) => all.AsSpan(i * frameSize, frameSize).ToArray();

        var snapshot = Path.Combine(_dir, "snap.jpg");
        var cutter = new FfmpegClipCutter(ffmpeg);
        await cutter.ExtractSnapshotAsync(segmentPath, TimeSpan.FromSeconds(frameInSegment / (double)Fps), snapshot, Ct);
        var snap = await Gray(ffmpeg, snapshot);
        Assert.Equal(frameSize, snap.Length);

        var atEvent = MeanAbsDiff(snap, Frame(frameInSegment));
        var before = MeanAbsDiff(snap, Frame(frameInSegment - 1));
        var after = MeanAbsDiff(snap, Frame(frameInSegment + 1));
        Console.WriteLine($"LIVE snapshot seg{segment} frame {frameInSegment}: MAD event {atEvent:0.00}, previous {before:0.00}, next {after:0.00}");
        Assert.True(atEvent * 4 < Math.Min(before, after), $"event {atEvent}, previous {before}, next {after}");
    }

    [Fact]
    public async Task Event_inside_the_last_frame_interval_gives_the_last_frame_of_the_segment()
    {
        var ffmpeg = Find("ffmpeg");
        if (ffmpeg is null) return;
        var encoders = System.Text.Encoding.UTF8.GetString(await Run(ffmpeg, "-hide_banner", "-encoders"));
        var filters = System.Text.Encoding.UTF8.GetString(await Run(ffmpeg, "-hide_banner", "-filters"));
        if (!encoders.Contains("libx264", StringComparison.Ordinal) || !filters.Contains(" geq ", StringComparison.Ordinal)) return;

        Directory.CreateDirectory(_dir);
        var wrote = await Run(ffmpeg, "-hide_banner", "-loglevel", "error", "-f", "lavfi",
            "-i", $"nullsrc=size={Width}x{Height}:rate={Fps}:duration=9,geq=lum='mod(N*37+X,256)':cb=128:cr=128",
            "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p", "-crf", "10", "-force_key_frames", "expr:gte(t,n_forced*1)",
            "-f", "segment", "-segment_format", "mpegts", "-segment_time", "3", "-reset_timestamps", "1", Path.Combine(_dir, "seg%d.ts"));
        Assert.Empty(wrote);

        var segmentPath = Path.Combine(_dir, "seg1.ts");
        var frameSize = Width * Height;
        var all = await Gray(ffmpeg, segmentPath);
        Assert.Equal(SegmentFrames * frameSize, all.Length);
        byte[] Frame(int i) => all.AsSpan(i * frameSize, frameSize).ToArray();

        var snapshot = Path.Combine(_dir, "snap.jpg");
        var cutter = new FfmpegClipCutter(ffmpeg);
        await cutter.ExtractSnapshotAsync(segmentPath, TimeSpan.FromSeconds(2.98), snapshot, Ct);
        var snap = await Gray(ffmpeg, snapshot);
        Assert.Equal(frameSize, snap.Length);

        var last = MeanAbsDiff(snap, Frame(SegmentFrames - 1));
        var previous = MeanAbsDiff(snap, Frame(SegmentFrames - 2));
        Console.WriteLine($"LIVE snapshot at 2.98 s of a 3 s segment: MAD last frame {last:0.00}, previous frame {previous:0.00}");
        Assert.True(last * 4 < previous, $"last {last}, previous {previous}");
    }
}
