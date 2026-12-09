using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;

namespace EagleEyes.Service.Tests;

/// <summary>The real FFmpeg, pointed at a port nothing listens on, ends in a way classified as CameraUnreachable.</summary>
public sealed class RecordingUnreachableCameraLiveTests
{
    [Fact]
    public async Task A_real_ffmpeg_against_a_refused_rtsp_port_is_classified_camera_unreachable()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffmpeg = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(dir => Path.Combine(dir, "ffmpeg"))
            .FirstOrDefault(File.Exists);
        if (ffmpeg is null) return;
        var ct = TestContext.Current.CancellationToken;

        var temp = Directory.CreateTempSubdirectory("eagleeyes-unreachable-");
        try
        {
            var options = new FfmpegRecordingOptions(new CameraId("cam-1"), "rtsp://127.0.0.1:9/x", temp.FullName)
            {
                RtspTimeout = TimeSpan.FromSeconds(2),
            };
            var launcher = new OsRecordingProcessLauncher(TimeProvider.System);
            await using var child = launcher.Start(
                options.Camera, ffmpeg, FfmpegRecordingArguments.Build(options), FfmpegRecordingArguments.ChildEnvironment);

            var exit = await child.Exited.WaitAsync(TimeSpan.FromSeconds(30), ct);

            Assert.NotEqual(0, exit.ExitCode);
            Assert.Equal(GapReason.CameraUnreachable, CameraRecordingSupervisor.Classify(exit));
        }
        finally
        {
            temp.Delete(recursive: true);
        }
    }
}
