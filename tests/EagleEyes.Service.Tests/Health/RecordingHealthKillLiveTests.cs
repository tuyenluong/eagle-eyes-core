using System.Diagnostics;
using System.Text.RegularExpressions;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Cameras;
using EagleEyes.Service.Health;
using EagleEyes.Service.Recording;
using Microsoft.Extensions.Logging;

namespace EagleEyes.Service.Tests.Health;

/// <summary>
/// A real FFmpeg child recording a test pattern is killed from outside. The health check the
/// /health/recording endpoint renders (RecordingHealth, fed by the supervisor's own diagnostics, with no
/// HTTP host) goes from 200 to 503 and back to 200, and the outage warning names the camera and the reason.
/// </summary>
public sealed class RecordingHealthKillLiveTests
{
    private const string CameraName = "cam-1";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task Killing_a_real_ffmpeg_turns_health_503_logs_the_outage_and_recovers_to_200()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffmpeg = FindOnPath("ffmpeg");
        if (ffmpeg is null) return;
        var ct = TestContext.Current.CancellationToken;
        if (!Regex.IsMatch(await EncodersAsync(ffmpeg, ct), @"\slibx264\s")) return;

        var temp = Directory.CreateTempSubdirectory("eagleeyes-healthkill-");
        try
        {
            var options = new FfmpegRecordingOptions(new CameraId(CameraName), "rtsp://unused/stream", temp.FullName)
            {
                SegmentLength = TimeSpan.FromSeconds(2),
            };
            var folder = FfmpegRecordingArguments.CameraDirectory(options);
            Directory.CreateDirectory(folder);

            // Same real-time lavfi source as the kill-gap test: encoded here with a keyframe every 2 s
            // in place of the recorder's stream copy; the segment muxer options are the built ones.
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
            var logger = new CapturingLogger<CameraRecordingSupervisor>();
            // A 4 s restart delay keeps the not-recording state visible long enough to poll for it.
            var backoff = new RestartBackoff(TimeSpan.FromSeconds(4), TimeSpan.FromSeconds(8), TimeSpan.FromMinutes(2));
            var supervisor = new CameraRecordingSupervisor(
                options.Camera,
                launcher,
                ffmpeg,
                arguments,
                backoff,
                new NullGapSink(),
                logger,
                TimeProvider.System,
                environment: FfmpegRecordingArguments.ChildEnvironment,
                segmentFolder: folder,
                pollInterval: TimeSpan.FromMilliseconds(500));
            var health = new RecordingHealth(
                true,
                () => new SupervisorDiagnostics(supervisor),
                new FixedCameras(new CameraInfo(CameraName, "Camera 1", "unused", true)));

            try
            {
                supervisor.Start();

                // (1) healthy while recording
                var up = await PollAsync(async () =>
                {
                    var r = await health.CheckAsync(ct);
                    return r.StatusCode == 200 && r.Cameras.Single().State == RecordingHealth.RecordingState ? r : null;
                }, ct);
                Assert.Equal(CameraName, up.Cameras.Single().Camera);
                Assert.Equal(0, up.Cameras.Single().RestartCount);
                var firstPid = Assert.Single(launcher.Pids);
                await PollAsync(() => Task.FromResult(Directory.GetFiles(folder, "*.ts").Length >= 2 ? "ok" : null), ct);

                // (2) kill the real process
                Process.GetProcessById(firstPid).Kill();

                // (3) not recording, 503, before the restart
                var down = await PollAsync(async () =>
                {
                    var r = await health.CheckAsync(ct);
                    return r.StatusCode == 503 ? r : null;
                }, ct);
                Assert.False(down.AllRecording);
                var line = Assert.Single(down.Cameras);
                Assert.Equal(CameraName, line.Camera);
                Assert.Equal("not recording", line.State);
                Assert.Single(launcher.Pids);
                Assert.False(string.IsNullOrEmpty(line.LastFailure));

                var warning = await PollAsync(() => Task.FromResult(logger.Entries.FirstOrDefault(e => e.Level == LogLevel.Warning
                    && e.State.TryGetValue("Reason", out var reason) && reason is GapReason.ProcessExited)), ct);
                Assert.Equal(CameraName, warning.State["Camera"]?.ToString());
                Assert.Equal(GapReason.ProcessExited, warning.State["Reason"]);
                Assert.True(warning.State.ContainsKey("GapStart"));
                Assert.Contains("Recording gap opened", warning.Message);
                Assert.Contains(CameraName, warning.Message);
                Assert.Contains("ProcessExited", warning.Message);
                Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.State.ContainsKey("GapStart"));

                // (4) recovered: new process, 200 again
                var recovered = await PollAsync(async () =>
                {
                    var r = await health.CheckAsync(ct);
                    return r.StatusCode == 200 && r.Cameras.Single().State == RecordingHealth.RecordingState ? r : null;
                }, ct);
                Assert.Equal(1, recovered.Cameras.Single().RestartCount);
                Assert.Equal(2, launcher.Pids.Count);
                Assert.NotEqual(firstPid, launcher.Pids[1]);
            }
            finally
            {
                await supervisor.StopAsync();
            }
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<T> PollAsync<T>(Func<Task<T?>> probe, CancellationToken ct) where T : class
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < Limit)
        {
            if (await probe() is { } value) return value;
            await Task.Delay(20, ct);
        }

        throw new TimeoutException($"Condition not reached within {Limit.TotalSeconds:0} s.");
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

    private sealed class SupervisorDiagnostics(CameraRecordingSupervisor supervisor) : IRecordingDiagnostics
    {
        public IReadOnlyList<RecordingDiagnostics> GetDiagnostics() => [supervisor.Diagnostics];
    }

    private sealed class FixedCameras(params CameraInfo[] items) : ICameraSource
    {
        public Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CameraInfo>>(items);
    }

    private sealed class NullGapSink : IRecordingGapSink
    {
        public Task RecordAsync(CameraId camera, DateTimeOffset start, DateTimeOffset end, GapReason reason, string? detail, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed record LogEntry(LogLevel Level, string Message, Dictionary<string, object?> State);

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly Lock _gate = new();
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get { lock (_gate) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs) values[key] = value;
            }

            lock (_gate) _entries.Add(new LogEntry(logLevel, formatter(state, exception), values));
        }
    }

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
