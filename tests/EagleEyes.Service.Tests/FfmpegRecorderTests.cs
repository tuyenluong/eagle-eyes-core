using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Cameras;
using EagleEyes.Service.Recording;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests;

public sealed class FfmpegRecorderTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly CameraId Cam1 = new("cam01");
    private static readonly CameraId Cam2 = new("cam02");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "eagleeyes-recorder-" + Guid.NewGuid().ToString("N"));
    private readonly ManualClock _clock = new(T0);
    private readonly FakeLauncher _launcher;

    public FfmpegRecorderTests() => _launcher = new FakeLauncher(_clock);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private FfmpegRecorder Create(RecordingOptions? options = null) =>
        new(new FakeCameras(), _launcher, new NullGapSink(),
            Options.Create(options ?? new RecordingOptions { OutputRoot = _root }),
            NullLoggerFactory.Instance, _clock,
            (_, ct) => Task.Delay(Timeout, ct));

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(5, Ct);
        }
    }

    [Fact]
    public async Task A_second_start_of_the_same_camera_does_not_start_a_second_process()
    {
        await using var recorder = Create();
        await recorder.StartAsync(Cam1, Ct);
        await recorder.StartAsync(new CameraId(" CAM01 "), Ct);
        await _launcher.NextAsync();

        await Task.Delay(100, Ct);
        Assert.Equal(1, _launcher.Started);
        Assert.Single(await recorder.GetStatusAsync(Ct));
    }

    [Fact]
    public async Task The_child_reads_the_MediaMTX_path_with_TZ_UTC0_and_writes_under_the_camera_directory()
    {
        await using var recorder = Create();
        await recorder.StartAsync(Cam1, Ct);
        var child = await _launcher.NextAsync();

        Assert.Equal("ffmpeg", child.FileName);
        Assert.Equal("UTC0", Assert.Contains("TZ", child.Environment!));
        Assert.Contains("rtsp://127.0.0.1:8554/path-one", child.Arguments);
        Assert.Equal(Cam1, child.Camera);
        Assert.StartsWith(Path.Combine(_root, "cam01"), child.Arguments[^1], StringComparison.Ordinal);
        Assert.Equal("60", child.Arguments[child.Arguments.ToList().IndexOf("-segment_time") + 1]);
        Assert.True(Directory.Exists(Path.Combine(_root, "cam01")));
    }

    [Fact]
    public async Task Stop_kills_the_child_and_removes_the_camera_from_the_status()
    {
        await using var recorder = Create();
        await recorder.StartAsync(Cam1, Ct);
        var child = await _launcher.NextAsync();

        await recorder.StopAsync(Cam1, Ct);

        Assert.True(child.Killed);
        Assert.Empty(await recorder.GetStatusAsync(Ct));

        await recorder.StartAsync(Cam1, Ct);
        await _launcher.NextAsync();
        Assert.Equal(2, _launcher.Started);
    }

    [Fact]
    public async Task Stop_of_a_camera_that_is_not_recording_does_nothing()
    {
        await using var recorder = Create();
        await recorder.StopAsync(Cam2, Ct);

        Assert.Empty(await recorder.GetStatusAsync(Ct));
        Assert.Equal(0, _launcher.Started);
    }

    [Fact]
    public async Task Status_lists_every_started_camera()
    {
        await using var recorder = Create();
        await recorder.StartAsync(Cam2, Ct);
        await recorder.StartAsync(Cam1, Ct);
        await _launcher.NextAsync();
        await _launcher.NextAsync();

        await UntilAsync(async () => (await recorder.GetStatusAsync(Ct)).All(s => s.Running));
        var status = await recorder.GetStatusAsync(Ct);
        Assert.Equal([Cam1, Cam2], status.Select(s => s.Camera));
        Assert.All(status, s => Assert.Equal(T0, s.StartedUtc));
    }

    [Fact]
    public async Task Dispose_stops_every_child()
    {
        var recorder = Create();
        await recorder.StartAsync(Cam1, Ct);
        await recorder.StartAsync(Cam2, Ct);
        var a = await _launcher.NextAsync();
        var b = await _launcher.NextAsync();

        await recorder.DisposeAsync();

        Assert.True(a.Killed);
        Assert.True(b.Killed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => recorder.StartAsync(Cam1, Ct));
    }

    [Fact]
    public async Task An_unknown_or_disabled_camera_is_refused_without_starting_a_process()
    {
        await using var recorder = Create();
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StartAsync(new CameraId("nope"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StartAsync(new CameraId("cam03"), Ct));

        Assert.Equal(0, _launcher.Started);
        Assert.Empty(await recorder.GetStatusAsync(Ct));
    }

    [Fact]
    public async Task The_recorder_declares_the_current_seam_version()
    {
        await using var recorder = Create();
        SeamCompatibility.EnsureSupported<IRecorder>(recorder, IRecorder.CurrentVersion);
        Assert.Equal(new SeamVersion(IRecorder.CurrentVersion), recorder.Version);
    }

    [Theory]
    [InlineData("relative/dir", 60)]
    [InlineData("", 60)]
    [InlineData(null, 0)]
    [InlineData(null, -2)]
    [InlineData(null, 61)]
    [InlineData(null, 1)]
    public void Options_with_a_relative_root_or_a_bad_segment_length_are_refused(string? root, int seconds)
    {
        var options = new RecordingOptions { OutputRoot = root ?? _root, SegmentSeconds = seconds };

        Assert.NotEmpty(RecordingOptionsValidator.Problems(options));
        Assert.Throws<OptionsValidationException>(() => Create(options));
        Assert.False(new RecordingOptionsValidator().Validate(null, options).Succeeded);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8554/")]
    [InlineData("rtsp://userinfo@127.0.0.1:8554/")]
    [InlineData("not a url")]
    public void A_media_server_url_that_is_not_plain_rtsp_is_refused(string url)
    {
        var options = new RecordingOptions { OutputRoot = _root, MediaServerRtspBaseUrl = url };

        Assert.NotEmpty(RecordingOptionsValidator.Problems(options));
    }

    [Fact]
    public void Valid_options_pass()
    {
        Assert.Empty(RecordingOptionsValidator.Problems(new RecordingOptions { OutputRoot = _root, SegmentSeconds = 2 }));
    }

    [Fact]
    public async Task The_host_resolves_the_recorder_without_starting_anything()
    {
        await using var app = EagleEyesHost.Build(
            ["--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
             "--MediaServer:ReconcileEnabled=false", $"--Recording:OutputRoot={_root}"],
            s => s.AddSingleton<IRecordingProcessLauncher>(_launcher));

        var recorder = app.Services.GetRequiredService<IRecorder>();

        Assert.IsType<FfmpegRecorder>(recorder);
        Assert.Same(recorder, app.Services.GetRequiredService<IRecorder>());
        Assert.IsType<DbRecordingGapSink>(app.Services.GetRequiredService<IRecordingGapSink>());
        Assert.Empty(await recorder.GetStatusAsync(Ct));
        Assert.Equal(0, _launcher.Started);
    }

    [Fact]
    public async Task The_host_refuses_to_build_a_recorder_without_an_output_root()
    {
        await using var app = EagleEyesHost.Build(
            ["--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
             "--MediaServer:ReconcileEnabled=false", "--Recording:OutputRoot=relative"]);

        Assert.Throws<OptionsValidationException>(() => app.Services.GetRequiredService<IRecorder>());
    }

    private sealed class FakeCameras : ICameraSource
    {
        public Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CameraInfo>>(
            [
                new CameraInfo("cam01", "One", "path-one", true),
                new CameraInfo("cam02", "Two", "path-two", true),
                new CameraInfo("cam03", "Three", "path-three", false),
            ]);
    }

    private sealed class NullGapSink : IRecordingGapSink
    {
        public Task RecordAsync(CameraId camera, DateTimeOffset start, DateTimeOffset end, GapReason reason, string? detail, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeProcess(CameraId camera, string fileName, IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environment, DateTimeOffset startedUtc) : IRecordingProcess
    {
        private readonly TaskCompletionSource<RecordingProcessExit> _exit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CameraId Camera { get; } = camera;
        public string FileName { get; } = fileName;
        public IReadOnlyList<string> Arguments { get; } = arguments;
        public IReadOnlyDictionary<string, string>? Environment { get; } = environment;
        public DateTimeOffset StartedUtc { get; } = startedUtc;
        public Task<RecordingProcessExit> Exited => _exit.Task;
        public bool Killed { get; private set; }

        public Task KillAsync(CancellationToken cancellationToken)
        {
            Killed = true;
            _exit.TrySetResult(new RecordingProcessExit(137, null));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher(TimeProvider clock) : IRecordingProcessLauncher
    {
        private readonly System.Threading.Channels.Channel<FakeProcess> _started =
            System.Threading.Channels.Channel.CreateUnbounded<FakeProcess>();
        private int _count;

        public int Started => Volatile.Read(ref _count);

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments) =>
            Record(new FakeProcess(camera, fileName, arguments, null, clock.GetUtcNow()));

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string> environment) =>
            Record(new FakeProcess(camera, fileName, arguments, environment, clock.GetUtcNow()));

        private FakeProcess Record(FakeProcess process)
        {
            Interlocked.Increment(ref _count);
            _started.Writer.TryWrite(process);
            return process;
        }

        public async Task<FakeProcess> NextAsync() =>
            await _started.Reader.ReadAsync().AsTask().WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }
}
