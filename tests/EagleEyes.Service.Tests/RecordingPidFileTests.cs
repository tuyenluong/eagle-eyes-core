using System.Diagnostics;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

public sealed class RecordingPidFileTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly CameraId Cam = new("cam-1");
    private const int ChildPid = 4242;
    private const int OrphanPid = 999;

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "eagleeyes-pidfile-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _events = [];
    private readonly FakeInspector _inspector;
    private readonly FakeLauncher _launcher;

    public RecordingPidFileTests()
    {
        Directory.CreateDirectory(_folder);
        _inspector = new FakeInspector(_events);
        _launcher = new FakeLauncher(_events);
        _inspector.Running[ChildPid] = new RecordedProcessIdentity(ChildPid, T0, "ffmpeg");
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, recursive: true);
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string PidPath => Path.Combine(_folder, RecordingPidFile.FileName);

    private CameraRecordingSupervisor Create(IRecordingProcessInspector? inspector = null) =>
        new(Cam, _launcher, "ffmpeg", ["-nostdin"], RestartBackoff.CreateDefault(), new NullGapSink(),
            NullLogger<CameraRecordingSupervisor>.Instance, TimeProvider.System,
            (_, ct) => Task.Delay(System.Threading.Timeout.Infinite, ct),
            pidFile: RecordingPidFile.ForFolder(_folder, inspector ?? _inspector, NullLogger.Instance));

    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(5, Ct);
        }
    }

    private void Leave(RecordedProcessIdentity identity) => File.WriteAllText(PidPath, RecordingPidFile.Format(identity));

    private string[] Events()
    {
        lock (_events) return [.. _events];
    }

    [Fact]
    public async Task The_file_names_the_running_child_and_is_removed_when_it_is_stopped()
    {
        await using var supervisor = Create();
        supervisor.Start();
        await _launcher.NextAsync();

        await UntilAsync(() => File.Exists(PidPath));
        Assert.Equal(_inspector.Running[ChildPid], RecordingPidFile.Parse(await File.ReadAllTextAsync(PidPath, Ct)));
        Assert.False(File.Exists(PidPath + ".tmp"));

        await supervisor.StopAsync();
        Assert.False(File.Exists(PidPath));
    }

    [Fact]
    public async Task The_file_is_removed_when_the_child_exits()
    {
        await using var supervisor = Create();
        supervisor.Start();
        var child = await _launcher.NextAsync();
        await UntilAsync(() => File.Exists(PidPath));

        child.Exit();
        await UntilAsync(() => !File.Exists(PidPath));
    }

    [Fact]
    public async Task A_file_for_a_dead_pid_is_removed_without_a_kill()
    {
        Leave(new RecordedProcessIdentity(OrphanPid, T0, "ffmpeg"));
        await using var supervisor = Create();
        supervisor.Start();
        await _launcher.NextAsync();

        Assert.Equal(["start"], Events());
        await UntilAsync(() => File.Exists(PidPath) && File.ReadAllText(PidPath).Contains($"pid={ChildPid}\n", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_live_process_matching_the_file_is_killed_before_the_new_start()
    {
        var orphan = new RecordedProcessIdentity(OrphanPid, T0.AddMinutes(-5), "ffmpeg");
        _inspector.Running[OrphanPid] = orphan;
        Leave(orphan);
        await using var supervisor = Create();
        supervisor.Start();
        await _launcher.NextAsync();

        Assert.Equal([$"kill {OrphanPid}", "start"], Events());
        Assert.Equal(1, _launcher.Started);
    }

    [Theory]
    [InlineData(60, "ffmpeg")]
    [InlineData(0, "postgres")]
    public async Task A_pid_reused_by_another_process_is_not_killed(int startSecondsLater, string name)
    {
        Leave(new RecordedProcessIdentity(OrphanPid, T0, "ffmpeg"));
        _inspector.Running[OrphanPid] = new RecordedProcessIdentity(OrphanPid, T0.AddSeconds(startSecondsLater), name);
        await using var supervisor = Create();
        supervisor.Start();
        await _launcher.NextAsync();

        Assert.Equal(["start"], Events());
    }

    [Theory]
    [InlineData("")]
    [InlineData("not a pid file")]
    [InlineData("pid=abc\nstarted=1\nname=ffmpeg\n")]
    [InlineData("pid=999\nname=ffmpeg\n")]
    [InlineData("pid=999\nstarted=99999999999999999999999\nname=ffmpeg\n")]
    public async Task A_corrupt_file_is_removed_and_recording_starts(string content)
    {
        _inspector.Running[OrphanPid] = new RecordedProcessIdentity(OrphanPid, T0, "ffmpeg");
        await File.WriteAllTextAsync(PidPath, content, Ct);
        await using var supervisor = Create();
        supervisor.Start();
        await _launcher.NextAsync();

        Assert.Equal(["start"], Events());
    }

    [Fact]
    public async Task A_real_process_left_by_a_crashed_run_is_killed_before_the_next_start()
    {
        if (OperatingSystem.IsWindows()) return;

        // Start sleep itself, not through /bin/sh: on macOS /bin/sh re-execs into bash just after
        // start, so the name recorded by Write ("sh") could differ from the one seen at reclaim ("bash"),
        // and the name guard against pid reuse would rightly leave the orphan running.
        using var orphan = Process.Start(new ProcessStartInfo("/bin/sleep") { ArgumentList = { "30" } })!;
        try
        {
            // What a run that died hard leaves behind: the file, and the process still running.
            RecordingPidFile.ForFolder(_folder, OsRecordingProcessInspector.Instance, NullLogger.Instance).Write(orphan.Id);
            Assert.True(File.Exists(PidPath));

            _launcher.OnStart = () => { };
            await using var supervisor = Create(OsRecordingProcessInspector.Instance);
            supervisor.Start();
            await _launcher.NextAsync();

            // The kill is asynchronous at the OS level, so wait a bounded time instead of reading HasExited once.
            Assert.True(orphan.WaitForExit(TimeSpan.FromSeconds(10)), "the orphan was still running 10 s after the next start");
        }
        finally
        {
            if (!orphan.HasExited) orphan.Kill(entireProcessTree: true);
        }
    }

    [Fact]
    public async Task The_os_inspector_does_not_kill_a_live_process_whose_identity_differs()
    {
        if (OperatingSystem.IsWindows()) return;

        using var other = Process.Start(new ProcessStartInfo("/bin/sh") { ArgumentList = { "-c", "sleep 30; echo done" } })!;
        try
        {
            var seen = OsRecordingProcessInspector.Instance.Describe(other.Id);
            Assert.NotNull(seen);
            Leave(seen.Value with { StartTimeUtc = seen.Value.StartTimeUtc.AddHours(-1) });

            await RecordingPidFile.ForFolder(_folder, OsRecordingProcessInspector.Instance, NullLogger.Instance).ReclaimAsync(Ct);

            Assert.False(other.HasExited);
            Assert.False(File.Exists(PidPath));
        }
        finally
        {
            if (!other.HasExited) other.Kill(entireProcessTree: true);
        }
    }

    private sealed class FakeInspector(List<string> events) : IRecordingProcessInspector
    {
        public Dictionary<int, RecordedProcessIdentity> Running { get; } = [];

        public RecordedProcessIdentity? Describe(int processId)
        {
            lock (Running) return Running.TryGetValue(processId, out var identity) ? identity : null;
        }

        public Task KillTreeAsync(int processId, CancellationToken cancellationToken)
        {
            lock (events) events.Add($"kill {processId}");
            lock (Running) Running.Remove(processId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeProcess : IRecordingProcess
    {
        private readonly TaskCompletionSource<RecordingProcessExit> _exit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset StartedUtc { get; } = T0;
        public int? ProcessId => ChildPid;
        public Task<RecordingProcessExit> Exited => _exit.Task;

        public void Exit() => _exit.TrySetResult(new RecordingProcessExit(1, null));

        public Task KillAsync(CancellationToken cancellationToken)
        {
            Exit();
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeLauncher(List<string> events) : IRecordingProcessLauncher
    {
        private readonly System.Threading.Channels.Channel<FakeProcess> _started =
            System.Threading.Channels.Channel.CreateUnbounded<FakeProcess>();
        private int _count;

        public Action? OnStart { get; set; }

        public int Started => Volatile.Read(ref _count);

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments)
        {
            OnStart?.Invoke();
            lock (events) events.Add("start");
            Interlocked.Increment(ref _count);
            var process = new FakeProcess();
            _started.Writer.TryWrite(process);
            return process;
        }

        public async Task<FakeProcess> NextAsync() =>
            await _started.Reader.ReadAsync().AsTask().WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    private sealed class NullGapSink : IRecordingGapSink
    {
        public Task RecordAsync(CameraId camera, DateTimeOffset start, DateTimeOffset end, GapReason reason, string? detail, CancellationToken cancellationToken) =>
            Task.CompletedTask;
    }
}
