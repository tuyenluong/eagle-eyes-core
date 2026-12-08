using System.Collections.Concurrent;
using EagleEyes.Core;
using EagleEyes.Service.Cameras;
using EagleEyes.Service.Recording;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

public sealed class RecordingHostedServiceTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly CameraId Cam1 = new("cam01");
    private static readonly CameraId Cam2 = new("cam02");
    private static readonly CameraId Cam4 = new("cam04");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "eagleeyes-recording-host-" + Guid.NewGuid().ToString("N"));
    private readonly FakeRecorder _recorder = new();

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly CameraInfo[] Cameras =
    [
        new("cam01", "One", "path-one", true),
        new("cam02", "Two", "path-two", true),
        new("cam03", "Three", "path-three", false),
        new("cam04", "Four", "path-four", true),
    ];

    private static CameraId[] Ids(IEnumerable<CameraId> ids) => [.. ids.OrderBy(c => c.Value, StringComparer.Ordinal)];

    private RecordingHostedService Create(bool enabled, Func<IRecorder>? factory = null) =>
        new(enabled, factory ?? (() => _recorder), new ListSource(Cameras), NullLogger<RecordingHostedService>.Instance);

    private static string[] HostArgs(params string[] extra) =>
    [
        "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
        "--MediaServer:ReconcileEnabled=false", .. extra,
    ];

    [Fact]
    public async Task Disabled_starts_nothing_and_never_resolves_the_recorder()
    {
        var resolved = 0;
        using var service = Create(false, () => { resolved++; return _recorder; });

        await service.StartAsync(Ct);
        await service.Starting;
        await service.StopAsync(Ct);

        Assert.Equal(0, resolved);
        Assert.Empty(_recorder.StartCalls);
        Assert.Empty(_recorder.StopCalls);
    }

    [Fact]
    public async Task Enabled_starts_exactly_the_enabled_cameras()
    {
        using var service = Create(true);

        await service.StartAsync(Ct);
        await service.Starting.WaitAsync(Timeout, Ct);

        Assert.Equal([Cam1, Cam2, Cam4], Ids(_recorder.StartCalls));
    }

    [Fact]
    public async Task One_camera_failing_to_start_does_not_prevent_the_others()
    {
        _recorder.FailStart.Add(Cam2);
        using var service = Create(true);

        await service.StartAsync(Ct);
        await service.Starting.WaitAsync(Timeout, Ct);

        Assert.Equal([Cam1, Cam4], Ids(_recorder.Running));
        Assert.Contains(Cam2, _recorder.StartCalls);
    }

    [Fact]
    public async Task Stop_stops_every_started_camera_even_when_one_stop_fails()
    {
        _recorder.FailStop.Add(Cam1);
        using var service = Create(true);
        await service.StartAsync(Ct);
        await service.Starting.WaitAsync(Timeout, Ct);
        // A camera started by someone else, reported only through the status.
        await _recorder.StartAsync(new CameraId("cam09"), Ct);

        await service.StopAsync(Ct);

        Assert.Equal([Cam1, Cam2, Cam4, new CameraId("cam09")], Ids(_recorder.StopCalls));
    }

    [Fact]
    public async Task The_default_host_starts_and_stops_with_recording_off_and_no_output_root()
    {
        var launcher = new FakeLauncher();
        await using var app = EagleEyesHost.Build(HostArgs(), s => s.AddSingleton<IRecordingProcessLauncher>(launcher));

        await app.StartAsync(Ct);
        await app.StopAsync(Ct);

        Assert.Equal(0, launcher.Started);
    }

    [Fact]
    public async Task The_host_records_the_enabled_cameras_and_kills_every_child_at_stop()
    {
        var launcher = new FakeLauncher();
        await using var app = EagleEyesHost.Build(
            HostArgs("--Recording:Enabled=true", $"--Recording:OutputRoot={_root}"),
            s => s.AddSingleton<IRecordingProcessLauncher>(launcher));

        await app.StartAsync(Ct);
        // appsettings.json enables cam01 and cam02 and disables cam03.
        var a = await launcher.NextAsync();
        var b = await launcher.NextAsync();
        Assert.Equal(["cam01", "cam02"], new[] { a.Camera.Value, b.Camera.Value }.Order().ToArray());

        await app.StopAsync(Ct);

        Assert.True(a.Killed);
        Assert.True(b.Killed);
        Assert.Equal(2, launcher.Started);
        Assert.Empty(await app.Services.GetRequiredService<IRecorder>().GetStatusAsync(Ct));
    }

    [Fact]
    public async Task The_host_refuses_to_start_recording_without_an_absolute_output_root()
    {
        await using var app = EagleEyesHost.Build(HostArgs("--Recording:Enabled=true", "--Recording:OutputRoot=relative"),
            s => s.AddSingleton<IRecordingProcessLauncher>(new FakeLauncher()));

        await Assert.ThrowsAsync<Microsoft.Extensions.Options.OptionsValidationException>(() => app.StartAsync(Ct));
    }

    private sealed class ListSource(params CameraInfo[] cameras) : ICameraSource
    {
        public Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CameraInfo>>(cameras);
    }

    private sealed class FakeRecorder : IRecorder
    {
        private readonly ConcurrentDictionary<CameraId, bool> _running = new();

        public HashSet<CameraId> FailStart { get; } = [];
        public HashSet<CameraId> FailStop { get; } = [];
        public ConcurrentQueue<CameraId> StartCalls { get; } = new();
        public ConcurrentQueue<CameraId> StopCalls { get; } = new();
        public IEnumerable<CameraId> Running => _running.Keys;
        public SeamVersion Version => new(IRecorder.CurrentVersion);

        public Task StartAsync(CameraId camera, CancellationToken cancellationToken)
        {
            StartCalls.Enqueue(camera);
            if (FailStart.Contains(camera)) throw new InvalidOperationException("start refused");
            _running[camera] = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CameraId camera, CancellationToken cancellationToken)
        {
            StopCalls.Enqueue(camera);
            if (FailStop.Contains(camera)) throw new InvalidOperationException("stop refused");
            _running.TryRemove(camera, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RecorderStatus>> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RecorderStatus>>(
                [.. _running.Keys.Select(c => new RecorderStatus(c, true, DateTimeOffset.UnixEpoch))]);
    }

    private sealed class FakeProcess(CameraId camera) : IRecordingProcess
    {
        private readonly TaskCompletionSource<RecordingProcessExit> _exit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public CameraId Camera { get; } = camera;
        public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;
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

    private sealed class FakeLauncher : IRecordingProcessLauncher
    {
        private readonly System.Threading.Channels.Channel<FakeProcess> _started =
            System.Threading.Channels.Channel.CreateUnbounded<FakeProcess>();
        private int _count;

        public int Started => Volatile.Read(ref _count);

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments) =>
            Record(new FakeProcess(camera));

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string> environment) =>
            Record(new FakeProcess(camera));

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
