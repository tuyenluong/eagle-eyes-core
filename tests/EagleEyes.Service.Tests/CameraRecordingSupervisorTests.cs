using System.Threading.Channels;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

public sealed class CameraRecordingSupervisorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly CameraId Cam = new("cam-1");

    private readonly ManualClock _clock = new(T0);
    private readonly FakeLauncher _launcher;
    private readonly FakeGapSink _gaps = new();
    private readonly List<TimeSpan> _delays = [];

    public CameraRecordingSupervisorTests() => _launcher = new FakeLauncher(_clock);

    private CameraRecordingSupervisor Create(Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(Cam, _launcher, "ffmpeg", ["-nostdin"], RestartBackoff.CreateDefault(), _gaps,
            NullLogger<CameraRecordingSupervisor>.Instance, _clock,
            delay ?? ((d, _) =>
            {
                lock (_delays) _delays.Add(d);
                _clock.Advance(d);
                return Task.CompletedTask;
            }));

    // The status is set just after the launcher returns, so it is polled rather than read once.
    private static async Task UntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task A_child_that_exits_is_restarted_after_1_s_then_2_s()
    {
        await using var supervisor = Create();
        supervisor.Start();

        var first = await _launcher.NextAsync();
        await UntilAsync(() => supervisor.Status.Running);
        _clock.Advance(TimeSpan.FromSeconds(10));
        first.Exit(1, "boom");

        var second = await _launcher.NextAsync();
        second.Exit(1, null);

        var third = await _launcher.NextAsync();
        Assert.Equal([TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)], _delays);
        await UntilAsync(() => supervisor.Status.StartedUtc == third.StartedUtc);

        await supervisor.StopAsync();
        Assert.True(third.Killed);
        Assert.False(supervisor.Status.Running);
    }

    [Fact]
    public async Task An_outage_is_reported_as_one_gap_from_exit_to_next_start()
    {
        await using var supervisor = Create();
        supervisor.Start();

        var first = await _launcher.NextAsync();
        _clock.Advance(TimeSpan.FromSeconds(30));
        first.Exit(183, "Connection refused");
        var second = await _launcher.NextAsync();

        await supervisor.StopAsync();

        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal(Cam, gap.Camera);
        Assert.Equal(T0.AddSeconds(30), gap.Start);
        Assert.Equal(T0.AddSeconds(31), gap.End);
        Assert.Equal(second.StartedUtc, gap.End);
        Assert.Equal(GapReason.ProcessExited, gap.Reason);
        Assert.Equal("exit code 183: Connection refused", gap.Detail);
    }

    [Fact]
    public async Task A_failed_first_start_is_reported_as_one_start_failed_gap()
    {
        _launcher.FailNextStarts(2);
        await using var supervisor = Create();
        supervisor.Start();

        var child = await _launcher.NextAsync();
        await supervisor.StopAsync();

        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal(GapReason.StartFailed, gap.Reason);
        Assert.Contains("ffmpeg not found", gap.Detail);
        Assert.Equal(T0, gap.Start);
        Assert.Equal(child.StartedUtc, gap.End);
    }

    [Fact]
    public async Task A_failed_restart_after_an_exit_stays_one_process_exited_gap()
    {
        await using var supervisor = Create();
        supervisor.Start();

        var first = await _launcher.NextAsync();
        _launcher.FailNextStarts(1);
        first.Exit(1, "boom");
        await _launcher.NextAsync();
        await supervisor.StopAsync();

        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal(GapReason.ProcessExited, gap.Reason);
        Assert.Equal("exit code 1: boom", gap.Detail);
    }

    [Fact]
    public async Task A_gap_that_does_not_end_after_it_starts_is_not_reported()
    {
        await using var supervisor = Create((_, _) => Task.CompletedTask);
        supervisor.Start();

        (await _launcher.NextAsync()).Exit(1, null);
        await _launcher.NextAsync();
        await supervisor.StopAsync();

        Assert.Empty(_gaps.Recorded);
    }

    [Fact]
    public async Task A_requested_stop_kills_the_child_without_restart_or_gap()
    {
        await using var supervisor = Create();
        supervisor.Start();
        var child = await _launcher.NextAsync();

        await supervisor.StopAsync().WaitAsync(Timeout, TestContext.Current.CancellationToken);

        Assert.True(child.Killed);
        Assert.True(child.Disposed);
        Assert.Equal(1, _launcher.Started);
        Assert.Empty(_gaps.Recorded);
        Assert.Empty(_delays);
        Assert.False(supervisor.Status.Running);
    }

    [Fact]
    public async Task A_failure_to_record_a_gap_does_not_stop_supervision()
    {
        _gaps.FailNext = true;
        await using var supervisor = Create();
        supervisor.Start();

        (await _launcher.NextAsync()).Exit(1, "first");
        var second = await _launcher.NextAsync();
        _clock.Advance(TimeSpan.FromSeconds(5));
        second.Exit(2, "second");
        await _launcher.NextAsync();

        await supervisor.StopAsync();

        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal("exit code 2: second", gap.Detail);
        Assert.Equal(3, _launcher.Started);
    }

    [Fact]
    public async Task Stopping_during_a_backoff_ends_promptly_without_starting_a_child()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var supervisor = Create((_, ct) =>
        {
            waiting.TrySetResult();
            return Task.Delay(System.Threading.Timeout.Infinite, ct);
        });
        supervisor.Start();

        (await _launcher.NextAsync()).Exit(1, null);
        await waiting.Task.WaitAsync(Timeout, TestContext.Current.CancellationToken);
        await supervisor.StopAsync().WaitAsync(Timeout, TestContext.Current.CancellationToken);

        Assert.Equal(1, _launcher.Started);
        Assert.Empty(_gaps.Recorded);
        Assert.False(supervisor.Status.Running);
    }

    [Fact]
    public async Task The_os_launcher_captures_exit_code_and_last_stderr_line_and_kills_the_tree()
    {
        if (OperatingSystem.IsWindows()) return;

        var launcher = new OsRecordingProcessLauncher(TimeProvider.System);
        await using (var exiting = launcher.Start(Cam, "/bin/sh", ["-c", "echo first >&2; echo last >&2; echo >&2; exit 3"]))
        {
            var exit = await exiting.Exited.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.Equal(3, exit.ExitCode);
            Assert.Equal("last", exit.LastErrorLine);
        }

        await using var sleeping = launcher.Start(Cam, "/bin/sh", ["-c", "sleep 30; echo done"]);
        Assert.False(sleeping.Exited.IsCompleted);
        await sleeping.KillAsync(CancellationToken.None).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(sleeping.Exited.IsCompleted);
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        private long _ticks = start.UtcTicks;

        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    }

    private sealed class FakeProcess(DateTimeOffset startedUtc) : IRecordingProcess
    {
        private readonly TaskCompletionSource<RecordingProcessExit> _exit =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public DateTimeOffset StartedUtc { get; } = startedUtc;
        public Task<RecordingProcessExit> Exited => _exit.Task;
        public bool Killed { get; private set; }
        public bool Disposed { get; private set; }

        public void Exit(int code, string? lastLine) => _exit.TrySetResult(new RecordingProcessExit(code, lastLine));

        public Task KillAsync(CancellationToken cancellationToken)
        {
            Killed = true;
            _exit.TrySetResult(new RecordingProcessExit(137, null));
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeLauncher(TimeProvider clock) : IRecordingProcessLauncher
    {
        private readonly Channel<FakeProcess> _started = Channel.CreateUnbounded<FakeProcess>();
        private int _count;
        private int _failures;

        /// <summary>Makes the next <paramref name="count"/> starts throw.</summary>
        public void FailNextStarts(int count) => Volatile.Write(ref _failures, count);

        public int Started => Volatile.Read(ref _count);

        public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments)
        {
            if (Interlocked.Decrement(ref _failures) >= 0) throw new InvalidOperationException("ffmpeg not found");
            Interlocked.Exchange(ref _failures, 0);
            Interlocked.Increment(ref _count);
            var process = new FakeProcess(clock.GetUtcNow());
            _started.Writer.TryWrite(process);
            return process;
        }

        public async Task<FakeProcess> NextAsync() =>
            await _started.Reader.ReadAsync().AsTask().WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    private sealed record Gap(CameraId Camera, DateTimeOffset Start, DateTimeOffset End, GapReason Reason, string? Detail);

    private sealed class FakeGapSink : IRecordingGapSink
    {
        private readonly List<Gap> _recorded = [];

        public bool FailNext { get; set; }

        public IReadOnlyList<Gap> Recorded
        {
            get { lock (_recorded) return [.. _recorded]; }
        }

        public Task RecordAsync(CameraId camera, DateTimeOffset start, DateTimeOffset end, GapReason reason, string? detail, CancellationToken cancellationToken)
        {
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("database down");
            }

            lock (_recorded) _recorded.Add(new Gap(camera, start, end, reason, detail));
            return Task.CompletedTask;
        }
    }
}
