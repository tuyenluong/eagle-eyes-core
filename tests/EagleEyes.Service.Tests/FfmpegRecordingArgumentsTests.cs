using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using EagleEyes.Core;
using EagleEyes.Service.Recording;

namespace EagleEyes.Service.Tests;

public sealed class FfmpegRecordingArgumentsTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "rec");
    private static readonly Regex StampedName = new(@"^\d{8}T\d{6}Z\.ts$");

    private static FfmpegRecordingOptions Typical(string url = "rtsp://10.0.0.5:554/stream1") =>
        new(new CameraId("cam-1"), url, Root);

    [Fact]
    public void A_typical_camera_gets_the_exact_argument_list_in_order()
    {
        var args = FfmpegRecordingArguments.Build(Typical());

        string[] expected =
        [
            "-hide_banner", "-nostdin", "-loglevel", "error",
            "-rtsp_transport", "tcp", "-timeout", "10000000", "-i", "rtsp://10.0.0.5:554/stream1",
            "-map", "0:v:0",
            "-c", "copy",
            "-f", "segment",
            "-segment_format", "mpegts",
            "-segment_time", "60",
            "-reset_timestamps", "1",
            "-strftime", "1",
            Path.Combine(Root, "cam-1", "%Y%m%dT%H%M%SZ.ts"),
        ];
        Assert.Equal(expected, args);
    }

    [Fact]
    public void A_url_with_spaces_and_ampersands_stays_one_argument()
    {
        const string url = "rtsps://user:p&ss@cam.local/live stream?channel=1&subtype=0";

        var args = FfmpegRecordingArguments.Build(Typical(url));

        var i = IndexOf(args, "-i");
        Assert.Equal(url, args[i + 1]);
        Assert.Single(args, a => a.Contains("subtype", StringComparison.Ordinal));
    }

    [Fact]
    public void The_stream_is_copied_and_never_re_encoded()
    {
        var args = FfmpegRecordingArguments.Build(Typical());

        Assert.Equal("copy", args[IndexOf(args, "-c") + 1]);
        Assert.DoesNotContain(args, a => a.StartsWith("-c:", StringComparison.Ordinal)
            || a.StartsWith("-codec", StringComparison.Ordinal)
            || a.StartsWith("-vcodec", StringComparison.Ordinal)
            || a is "-g" or "-force_key_frames" or "-crf" or "-preset" or "-b:v");
        Assert.DoesNotContain(args, a => a.StartsWith("lib", StringComparison.Ordinal));
    }

    [Fact]
    public void Segment_time_equals_the_option()
    {
        var args = FfmpegRecordingArguments.Build(Typical() with { SegmentLength = TimeSpan.FromSeconds(120) });

        Assert.Equal("120", args[IndexOf(args, "-segment_time") + 1]);
    }

    [Fact]
    public void The_file_pattern_is_a_strftime_stamp_under_the_camera_directory_and_comes_last()
    {
        var options = Typical() with { Container = SegmentContainer.Mp4 };
        var args = FfmpegRecordingArguments.Build(options);

        Assert.Equal("1", args[IndexOf(args, "-strftime") + 1]);
        Assert.Equal("mp4", args[IndexOf(args, "-segment_format") + 1]);
        Assert.Equal(Path.Combine(Root, "cam-1", "%Y%m%dT%H%M%SZ.mp4"), args[^1]);
        Assert.Equal(Path.Combine(Root, "cam-1"), FfmpegRecordingArguments.CameraDirectory(options));
    }

    [Fact]
    public void A_percent_sign_in_the_directory_is_escaped_for_strftime()
    {
        var root = Path.Combine(Root, "100%");

        var args = FfmpegRecordingArguments.Build(new FfmpegRecordingOptions(new CameraId("cam-1"), "rtsp://h/s", root));

        Assert.Equal(Path.Combine(Root, "100%%", "cam-1", "%Y%m%dT%H%M%SZ.ts"), args[^1]);
    }

    [Fact]
    public void The_input_and_output_parts_can_be_taken_apart()
    {
        var options = Typical();
        string[] fileInput = ["-re", "-i", "/tmp/in.mp4"];

        var args = FfmpegRecordingArguments.Build(options, fileInput);

        Assert.Equal(
            ["-hide_banner", "-nostdin", "-loglevel", "error", .. fileInput, .. FfmpegRecordingArguments.OutputArguments(options)],
            args);
        Assert.Equal(["-rtsp_transport", "tcp", "-timeout", "10000000", "-i", options.RtspUrl], FfmpegRecordingArguments.InputArguments(options));
    }

    [Fact]
    public void The_rtsp_timeout_is_passed_to_ffmpeg_in_microseconds()
    {
        var options = Typical() with { RtspTimeout = TimeSpan.FromMilliseconds(2500) };

        Assert.Equal(
            ["-rtsp_transport", "tcp", "-timeout", "2500000", "-i", options.RtspUrl],
            FfmpegRecordingArguments.InputArguments(options));
    }

    [Fact]
    public void A_zero_rtsp_timeout_is_refused()
    {
        var options = Typical() with { RtspTimeout = TimeSpan.Zero };

        Assert.Throws<ArgumentException>(() => FfmpegRecordingArguments.Build(options));
    }

    [Fact]
    public void The_child_runs_in_utc_so_the_stamp_is_not_local_time()
    {
        Assert.Equal("UTC0", FfmpegRecordingArguments.ChildEnvironment["TZ"]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-2)]
    [InlineData(59)]
    [InlineData(1)]
    [InlineData(60.5)]
    public void A_segment_length_that_is_not_a_positive_multiple_of_two_whole_seconds_is_rejected(double seconds)
    {
        var options = Typical() with { SegmentLength = TimeSpan.FromSeconds(seconds) };

        Assert.Throws<ArgumentException>(() => FfmpegRecordingArguments.Build(options));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://cam.local/stream")]
    [InlineData("rtmp://cam.local/stream")]
    [InlineData("file:///tmp/in.mp4")]
    [InlineData("cam.local/stream")]
    public void An_empty_or_non_rtsp_url_is_rejected(string url)
    {
        Assert.Throws<ArgumentException>(() => FfmpegRecordingArguments.Build(Typical(url)));
    }

    [Fact]
    public void Rtsps_is_accepted()
    {
        var args = FfmpegRecordingArguments.Build(Typical("rtsps://cam.local:322/stream"));

        Assert.Equal("rtsps://cam.local:322/stream", args[IndexOf(args, "-i") + 1]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/dir")]
    public void A_relative_or_empty_output_directory_is_rejected(string directory)
    {
        var options = new FfmpegRecordingOptions(new CameraId("cam-1"), "rtsp://h/s", directory);

        Assert.Throws<ArgumentException>(() => FfmpegRecordingArguments.Build(options));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void A_camera_id_that_is_not_a_plain_directory_name_is_rejected(string id)
    {
        var options = new FfmpegRecordingOptions(new CameraId(id), "rtsp://h/s", Root);

        Assert.Throws<ArgumentException>(() => FfmpegRecordingArguments.Build(options));
    }

    [Fact]
    public void A_default_camera_id_is_rejected()
    {
        var options = new FfmpegRecordingOptions(default, "rtsp://h/s", Root);

        Assert.Throws<ArgumentException>(() => FfmpegRecordingArguments.Build(options));
    }

    [Fact]
    public async Task Real_ffmpeg_writes_utc_stamped_segments_with_the_built_output_arguments()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffmpeg = FindOnPath("ffmpeg");
        if (ffmpeg is null) return;
        var ct = TestContext.Current.CancellationToken;
        var (_, encoders) = await RunAsync(ffmpeg, ["-hide_banner", "-encoders"], ct);
        if (!Regex.IsMatch(encoders, @"\slibx264\s")) return;

        var temp = Directory.CreateTempSubdirectory("eagleeyes-ffmpeg-");
        try
        {
            // 6 s at 15 fps with a keyframe every 30 frames: the camera-side 2 s interval.
            var input = Path.Combine(temp.FullName, "in.mp4");
            var (generated, _) = await RunAsync(
                ffmpeg,
                ["-hide_banner", "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=15",
                 "-t", "6", "-c:v", "libx264", "-g", "30", "-keyint_min", "30", "-sc_threshold", "0",
                 "-pix_fmt", "yuv420p", "-an", input],
                ct);
            Assert.Equal(0, generated);

            var options = new FfmpegRecordingOptions(new CameraId("cam-1"), "rtsp://unused/stream", temp.FullName)
            {
                SegmentLength = TimeSpan.FromSeconds(2),
            };
            var cameraDirectory = FfmpegRecordingArguments.CameraDirectory(options);
            Directory.CreateDirectory(cameraDirectory);

            // -re reads at the native rate, so each segment opens in a different wall-clock second.
            var arguments = FfmpegRecordingArguments.Build(options, ["-re", "-i", input]);
            var launcher = new OsRecordingProcessLauncher(TimeProvider.System);
            var before = DateTimeOffset.UtcNow;
            await using var process = launcher.Start(options.Camera, ffmpeg, arguments, FfmpegRecordingArguments.ChildEnvironment);
            var exit = await process.Exited.WaitAsync(TimeSpan.FromSeconds(60), ct);
            var after = DateTimeOffset.UtcNow;

            Assert.True(exit.ExitCode == 0, $"ffmpeg exited {exit.ExitCode}: {exit.LastErrorLine}");
            var names = Directory.GetFiles(cameraDirectory).Select(Path.GetFileName).ToList();
            Assert.True(names.Count > 1, $"expected more than one segment, found: {string.Join(", ", names)}");
            Assert.All(names, name =>
            {
                Assert.Matches(StampedName, name);
                var stamp = DateTimeOffset.ParseExact(
                    name![..16], "yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
                Assert.InRange(stamp, before.AddSeconds(-1), after.AddSeconds(1));
            });
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }

    private static int IndexOf(IReadOnlyList<string> args, string value)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == value) return i;
        }

        Assert.Fail($"'{value}' is not in the argument list.");
        return -1;
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, name))
            .FirstOrDefault(File.Exists);

    private static async Task<(int ExitCode, string Output)> RunAsync(
        string fileName, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var info = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in arguments) info.ArgumentList.Add(a);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(60), ct);
        return (process.ExitCode, await stdout + await stderr);
    }
}
