using System.Threading.Channels;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.Extensions.Logging;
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

    private readonly CapturingLogger _log = new();

    private CameraRecordingSupervisor Create(Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(Cam, _launcher, "ffmpeg", ["-nostdin"], RestartBackoff.CreateDefault(), _gaps,
            _log, _clock,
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
        first.Exit(183, "Segment write failed");
        var second = await _launcher.NextAsync();

        await supervisor.StopAsync();

        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal(Cam, gap.Camera);
        Assert.Equal(T0.AddSeconds(30), gap.Start);
        Assert.Equal(T0.AddSeconds(31), gap.End);
        Assert.Equal(second.StartedUtc, gap.End);
        Assert.Equal(GapReason.ProcessExited, gap.Reason);
        Assert.Equal("exit code 183: Segment write failed", gap.Detail);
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
    public async Task An_ffmpeg_exit_writes_one_structured_gap_warning()
    {
        await using var supervisor = Create();
        supervisor.Start();

        var first = await _launcher.NextAsync();
        _clock.Advance(TimeSpan.FromSeconds(30));
        var exitAt = _clock.GetUtcNow();
        _launcher.FailNextStarts(2);
        first.Exit(183, "Segment write failed");
        await _launcher.NextAsync();
        await supervisor.StopAsync();

        var line = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Properties.ContainsKey("GapStart"));
        Assert.Contains("{Camera}", line.Template);
        Assert.Equal(Cam, line.Properties["Camera"]);
        Assert.Equal(GapReason.ProcessExited, line.Properties["Reason"]);
        Assert.Equal(exitAt, line.Properties["GapStart"]);
        Assert.Equal(183, line.Properties["ExitCode"]);
        Assert.Contains("Segment write failed", (string)line.Properties["Detail"]!);
    }

    [Theory]
    [InlineData("Error opening input files: Connection refused")]
    [InlineData("Error opening input files: Operation timed out")]
    [InlineData("Failed to resolve hostname cam.invalid: nodename nor servname provided, or not known")]
    public async Task An_exit_whose_last_line_says_the_source_is_unreachable_is_logged_as_camera_unreachable(string stderr)
    {
        await using var supervisor = Create();
        supervisor.Start();

        var first = await _launcher.NextAsync();
        _launcher.FailNextStarts(2);
        first.Exit(195, stderr);
        await _launcher.NextAsync();
        await supervisor.StopAsync();

        var line = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Properties.ContainsKey("GapStart"));
        Assert.Equal(GapReason.CameraUnreachable, line.Properties["Reason"]);
        Assert.Contains(stderr, (string)line.Properties["Detail"]!);
    }

    [Theory]
    [InlineData(137, null)]
    [InlineData(1, "Conversion failed!")]
    public void An_exit_with_no_unreachable_line_stays_process_exited(int code, string? stderr) =>
        Assert.Equal(GapReason.ProcessExited, CameraRecordingSupervisor.Classify(new RecordingProcessExit(code, stderr)));

    [Fact]
    public async Task A_start_failure_writes_one_structured_gap_warning_for_the_whole_outage()
    {
        _launcher.FailNextStarts(3);
        await using var supervisor = Create();
        supervisor.Start();

        await _launcher.NextAsync();
        await supervisor.StopAsync();

        var line = Assert.Single(_log.Entries, e => e.Level == LogLevel.Warning && e.Properties.ContainsKey("GapStart"));
        Assert.Equal(GapReason.StartFailed, line.Properties["Reason"]);
        Assert.Equal(T0, line.Properties["GapStart"]);
        Assert.Null(line.Properties["ExitCode"]);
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

        // The kill must land after the shell has really forked its child: if it lands while sh is still
        // forking, the tree walk only sees sh, the child survives holding stderr open, and Exited
        // (which waits for stderr EOF) does not complete for 30 s. So wait for the child pid first.
        var pidFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".pid");
        try
        {
            await using var sleeping = launcher.Start(Cam, "/bin/sh", ["-c", $"sleep 30 & echo $! > '{pidFile}'; wait"]);
            Assert.False(sleeping.Exited.IsCompleted);

            var childPid = 0;
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (childPid == 0 && DateTime.UtcNow < deadline)
            {
                if (File.Exists(pidFile) && int.TryParse((await File.ReadAllTextAsync(pidFile, TestContext.Current.CancellationToken)).Trim(), out var pid))
                    childPid = pid;
                else
                    await Task.Delay(20, TestContext.Current.CancellationToken);
            }
            Assert.NotEqual(0, childPid);

            await sleeping.KillAsync(CancellationToken.None).WaitAsync(Timeout, TestContext.Current.CancellationToken);
            await sleeping.Exited.WaitAsync(Timeout, TestContext.Current.CancellationToken);
            Assert.True(sleeping.Exited.IsCompleted);

            var gone = false;
            deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (!gone && DateTime.UtcNow < deadline)
            {
                try
                {
                    using var child = System.Diagnostics.Process.GetProcessById(childPid);
                    gone = child.HasExited;
                }
                catch (ArgumentException)
                {
                    gone = true;
                }
                if (!gone) await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            Assert.True(gone, "the grandchild process survived the tree kill");
        }
        finally
        {
            File.Delete(pidFile);
        }
    }

    private sealed class FakeSegmentWriter : ISegmentIndexWriter
    {
        private readonly List<ClosedSegment> _written = [];
        private readonly List<string> _calledFor = [];
        public bool Throw { get; set; }
        public int Calls { get; private set; }

        // Paths the index already holds; writing one again is a no-op, as in the database writer.
        public HashSet<string> Existing { get; } = new(StringComparer.Ordinal);

        public int CallsFor(string path)
        {
            lock (_calledFor) return _calledFor.Count(p => p == path);
        }

        public IReadOnlyList<ClosedSegment> Written
        {
            get { lock (_written) return [.. _written]; }
        }

        public Task<bool> RecordClosedAsync(CameraId camera, ClosedSegment segment, CancellationToken cancellationToken)
        {
            Calls++;
            lock (_calledFor) _calledFor.Add(segment.Path);
            if (Throw) throw new InvalidOperationException("database down");
            if (Existing.Contains(segment.Path)) return Task.FromResult(false);
            lock (_written) _written.Add(segment);
            return Task.FromResult(true);
        }
    }

    private sealed class SegmentRig : IAsyncDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "ee-seg-" + Guid.NewGuid().ToString("N"));
        private readonly SemaphoreSlim _ticks = new(0);

        public SegmentRig(
            CameraRecordingSupervisorTests t,
            Func<string, DateTimeOffset?>? lastWriteTimeOf = null,
            Func<string, long?>? sizeOf = null,
            Func<TimeSpan, CancellationToken, Task>? delay = null)
        {
            Directory.CreateDirectory(_folder);
            Writer = new FakeSegmentWriter();
            Supervisor = new CameraRecordingSupervisor(
                Cam, t._launcher, "ffmpeg", ["-nostdin"], RestartBackoff.CreateDefault(), t._gaps,
                NullLogger<CameraRecordingSupervisor>.Instance, t._clock,
                delay ?? ((_, _) => Task.CompletedTask), null, null, Writer, _folder, TimeSpan.FromSeconds(5),
                async (_, ct) => await _ticks.WaitAsync(ct), SegmentContainer.MpegTs,
                lastWriteTimeOf ?? (_ => null), sizeOf);
        }

        public FakeSegmentWriter Writer { get; }
        public CameraRecordingSupervisor Supervisor { get; }

        public string Touch(DateTimeOffset start)
        {
            var path = Path.Combine(_folder, start.ToString("yyyyMMdd'T'HHmmss'Z'") + ".ts");
            File.WriteAllText(path, "x");
            return path;
        }

        public string TouchEmpty(DateTimeOffset start)
        {
            var path = Path.Combine(_folder, start.ToString("yyyyMMdd'T'HHmmss'Z'") + ".ts");
            File.WriteAllBytes(path, []);
            return path;
        }

        public void Tick() => _ticks.Release();

        public async ValueTask DisposeAsync()
        {
            await Supervisor.DisposeAsync();
            Directory.Delete(_folder, true);
        }
    }

    [Fact]
    public async Task A_newer_file_closes_the_older_one_and_is_reported_once_even_when_polled_twice()
    {
        await using var rig = new SegmentRig(this);
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        rig.Touch(T0);

        rig.Tick();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Empty(rig.Writer.Written);

        rig.Touch(T0.AddSeconds(2));
        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 1);
        rig.Tick();
        rig.Tick();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        var seg = Assert.Single(rig.Writer.Written);
        Assert.Equal(T0, seg.StartedAt);
        Assert.Equal(T0.AddSeconds(2), seg.EndedAt);
        Assert.Equal(1, rig.Writer.Calls);
    }

    [Fact]
    public async Task A_child_exit_closes_the_last_file()
    {
        await using var rig = new SegmentRig(this);
        rig.Supervisor.Start();
        var child = await _launcher.NextAsync();
        rig.Touch(T0);
        _clock.Advance(TimeSpan.FromSeconds(3));
        child.Exit(1, "boom");

        await UntilAsync(() => rig.Writer.Written.Count == 1);
        var seg = rig.Writer.Written[0];
        Assert.Equal(T0, seg.StartedAt);
        Assert.Equal(T0.AddSeconds(3), seg.EndedAt);
    }

    [Fact]
    public async Task A_writer_that_throws_does_not_stop_the_supervisor()
    {
        await using var rig = new SegmentRig(this);
        rig.Writer.Throw = true;
        rig.Supervisor.Start();
        var first = await _launcher.NextAsync();
        rig.Touch(T0);
        rig.Touch(T0.AddSeconds(2));

        rig.Tick();
        await UntilAsync(() => rig.Writer.Calls >= 1);
        rig.Writer.Throw = false;
        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 1);

        first.Exit(1, null);
        await _launcher.NextAsync();
        Assert.True(rig.Supervisor.Status.Running || _launcher.Started >= 2);
    }

    [Fact]
    public async Task Leftovers_are_indexed_before_the_first_start_with_the_newest_closed_at_its_last_write()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-50) : null);
        var older = rig.Touch(T0.AddSeconds(-60));
        newest = rig.Touch(T0.AddSeconds(-58));
        rig.Supervisor.Start();
        await _launcher.NextAsync();

        Assert.Equal(2, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0.AddSeconds(-60), T0.AddSeconds(-58)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(newest, T0.AddSeconds(-58), T0.AddSeconds(-50)), rig.Writer.Written);

        rig.Touch(T0);
        rig.Touch(T0.AddSeconds(2));
        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 3);
        Assert.Equal(new ClosedSegment(rig.Writer.Written[2].Path, T0, T0.AddSeconds(2)), rig.Writer.Written[2]);
        Assert.Equal(1, rig.Writer.CallsFor(newest));
    }

    [Fact]
    public async Task A_leftover_that_ends_at_or_before_its_start_is_dropped()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-58) : null);
        newest = rig.Touch(T0.AddSeconds(-58));
        rig.Supervisor.Start();
        await _launcher.NextAsync();

        Assert.Empty(rig.Writer.Written);
    }

    [Fact]
    public async Task Leftovers_already_indexed_are_not_written_twice()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-50) : null);
        var older = rig.Touch(T0.AddSeconds(-60));
        newest = rig.Touch(T0.AddSeconds(-58));
        rig.Writer.Existing.Add(older);
        rig.Writer.Existing.Add(newest);
        rig.Supervisor.Start();
        var child = await _launcher.NextAsync();

        rig.Tick();
        rig.Tick();
        child.Exit(1, null);
        await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        Assert.Empty(rig.Writer.Written);
        Assert.Equal(1, rig.Writer.CallsFor(older));
        Assert.Equal(1, rig.Writer.CallsFor(newest));
    }

    [Fact]
    public async Task No_leftover_means_no_sweep_rows_and_no_service_down_gap()
    {
        await using var rig = new SegmentRig(this, _ => T0.AddSeconds(-50));
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        Assert.Equal(0, rig.Writer.Calls);
        Assert.Empty(_gaps.Recorded);
    }

    [Fact]
    public async Task A_writer_that_throws_during_the_sweep_still_lets_the_child_start()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-50) : null);
        rig.Writer.Throw = true;
        rig.Touch(T0.AddSeconds(-60));
        newest = rig.Touch(T0.AddSeconds(-58));
        rig.Supervisor.Start();

        await _launcher.NextAsync();
        await UntilAsync(() => rig.Supervisor.Status.Running);
        Assert.Equal(2, rig.Writer.Calls);
        Assert.Empty(rig.Writer.Written);
    }

    [Fact]
    public async Task Leftovers_report_one_service_down_gap_from_the_newest_last_write_to_the_new_start()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-50) : null);
        rig.Touch(T0.AddSeconds(-60));
        newest = rig.Touch(T0.AddSeconds(-58));
        rig.Supervisor.Start();
        var child = await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal(GapReason.ServiceDown, gap.Reason);
        Assert.Equal(T0.AddSeconds(-50), gap.Start);
        Assert.Equal(child.StartedUtc, gap.End);
    }

    [Fact]
    public async Task An_empty_newest_leftover_is_skipped_and_the_gap_starts_at_the_previous_files_last_write()
    {
        string? last = null;
        string? empty = null;
        await using var rig = new SegmentRig(this, p =>
            p == last ? T0.AddSeconds(-56.5) : p == empty ? T0.AddSeconds(-56) : null);
        var older = rig.Touch(T0.AddSeconds(-60));
        last = rig.Touch(T0.AddSeconds(-58));
        empty = rig.TouchEmpty(T0.AddSeconds(-56));
        rig.Supervisor.Start();
        var child = await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        Assert.Equal(2, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0.AddSeconds(-60), T0.AddSeconds(-58)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(last, T0.AddSeconds(-58), T0.AddSeconds(-56.5)), rig.Writer.Written);
        Assert.Equal(0, rig.Writer.CallsFor(empty));
        Assert.True(File.Exists(empty));
        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal(GapReason.ServiceDown, gap.Reason);
        Assert.Equal(T0.AddSeconds(-56.5), gap.Start);
        Assert.Equal(child.StartedUtc, gap.End);
    }

    [Fact]
    public async Task An_empty_middle_leftover_gets_no_row_and_its_span_is_an_unknown_gap()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-50) : null);
        var older = rig.Touch(T0.AddSeconds(-60));
        var empty = rig.TouchEmpty(T0.AddSeconds(-58));
        newest = rig.Touch(T0.AddSeconds(-56));
        rig.Supervisor.Start();
        var child = await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        Assert.Equal(2, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0.AddSeconds(-60), T0.AddSeconds(-58)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(newest, T0.AddSeconds(-56), T0.AddSeconds(-50)), rig.Writer.Written);
        Assert.Equal(0, rig.Writer.CallsFor(empty));
        Assert.Equal(2, _gaps.Recorded.Count);
        Assert.Contains(
            new Gap(Cam, T0.AddSeconds(-58), T0.AddSeconds(-56), GapReason.Unknown, "empty segment file " + Path.GetFileName(empty)),
            _gaps.Recorded);
        Assert.Contains(new Gap(Cam, T0.AddSeconds(-50), child.StartedUtc, GapReason.ServiceDown, null), _gaps.Recorded);
    }

    [Fact]
    public async Task A_middle_leftover_whose_size_cannot_be_read_is_kept()
    {
        string? newest = null;
        string? middle = null;
        await using var rig = new SegmentRig(
            this, p => p == newest ? T0.AddSeconds(-50) : null, p => p == middle ? null : new FileInfo(p).Length);
        var older = rig.Touch(T0.AddSeconds(-60));
        middle = rig.TouchEmpty(T0.AddSeconds(-58));
        newest = rig.Touch(T0.AddSeconds(-56));
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        Assert.Equal(3, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0.AddSeconds(-60), T0.AddSeconds(-58)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(middle, T0.AddSeconds(-58), T0.AddSeconds(-56)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(newest, T0.AddSeconds(-56), T0.AddSeconds(-50)), rig.Writer.Written);
        Assert.Equal(GapReason.ServiceDown, Assert.Single(_gaps.Recorded).Reason);
    }

    [Fact]
    public async Task When_every_leftover_is_empty_no_row_is_written_and_the_gap_starts_at_the_newest_last_write()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-57) : T0.AddSeconds(-59));
        rig.TouchEmpty(T0.AddSeconds(-60));
        newest = rig.TouchEmpty(T0.AddSeconds(-58));
        rig.Supervisor.Start();
        var child = await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        Assert.Equal(0, rig.Writer.Calls);
        var gap = Assert.Single(_gaps.Recorded);
        Assert.Equal(GapReason.ServiceDown, gap.Reason);
        Assert.Equal(T0.AddSeconds(-57), gap.Start);
        Assert.Equal(child.StartedUtc, gap.End);
    }

    [Fact]
    public async Task A_leftover_whose_size_cannot_be_read_is_kept()
    {
        string? newest = null;
        await using var rig = new SegmentRig(this, p => p == newest ? T0.AddSeconds(-50) : null, _ => null);
        var older = rig.Touch(T0.AddSeconds(-60));
        newest = rig.TouchEmpty(T0.AddSeconds(-58));
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        await rig.Supervisor.StopAsync();

        Assert.Equal(2, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0.AddSeconds(-60), T0.AddSeconds(-58)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(newest, T0.AddSeconds(-58), T0.AddSeconds(-50)), rig.Writer.Written);
        Assert.Equal(T0.AddSeconds(-50), Assert.Single(_gaps.Recorded).Start);
    }

    [Fact]
    public async Task A_later_poll_does_not_index_an_empty_leftover()
    {
        string? last = null;
        await using var rig = new SegmentRig(this, p => p == last ? T0.AddSeconds(-57) : null);
        last = rig.Touch(T0.AddSeconds(-60));
        var empty = rig.TouchEmpty(T0.AddSeconds(-56));
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        await UntilAsync(() => rig.Writer.Written.Count == 1);

        rig.Touch(T0);
        rig.Touch(T0.AddSeconds(2));
        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 2);
        rig.Tick();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(new ClosedSegment(last, T0.AddSeconds(-60), T0.AddSeconds(-57)), rig.Writer.Written[0]);
        Assert.Equal(new ClosedSegment(rig.Writer.Written[1].Path, T0, T0.AddSeconds(2)), rig.Writer.Written[1]);
        Assert.Equal(0, rig.Writer.CallsFor(empty));
    }

    // The backoff advances the clock, so the next child starts after the exit and the gap is reported.
    private SegmentRig ExitRig(Func<string, long?>? sizeOf = null) =>
        new(this, sizeOf: sizeOf, delay: (d, _) =>
        {
            _clock.Advance(d);
            return Task.CompletedTask;
        });

    [Fact]
    public async Task An_empty_newest_file_at_a_child_exit_is_not_indexed_and_the_gap_starts_at_its_start()
    {
        await using var rig = ExitRig();
        rig.Supervisor.Start();
        var first = await _launcher.NextAsync();
        var older = rig.Touch(T0);
        var empty = rig.TouchEmpty(T0.AddSeconds(2));
        _clock.Advance(TimeSpan.FromSeconds(3));
        first.Exit(137, null);
        var second = await _launcher.NextAsync();

        var seg = Assert.Single(rig.Writer.Written);
        Assert.Equal(new ClosedSegment(older, T0, T0.AddSeconds(2)), seg);
        Assert.Equal(0, rig.Writer.CallsFor(empty));
        await UntilAsync(() => _gaps.Recorded.Count == 1);
        var gap = _gaps.Recorded[0];
        Assert.Equal(GapReason.ProcessExited, gap.Reason);
        Assert.Equal(T0.AddSeconds(2), gap.Start);
        Assert.Equal(second.StartedUtc, gap.End);

        rig.Touch(T0.AddSeconds(10));
        rig.Touch(T0.AddSeconds(12));
        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 2);
        rig.Tick();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Equal(T0.AddSeconds(10), rig.Writer.Written[1].StartedAt);
        Assert.Equal(0, rig.Writer.CallsFor(empty));
    }

    [Fact]
    public async Task A_non_empty_newest_file_at_a_child_exit_is_closed_at_the_exit_and_the_gap_starts_there()
    {
        await using var rig = ExitRig();
        rig.Supervisor.Start();
        var first = await _launcher.NextAsync();
        var older = rig.Touch(T0);
        var newest = rig.Touch(T0.AddSeconds(2));
        _clock.Advance(TimeSpan.FromSeconds(3));
        first.Exit(137, null);
        var second = await _launcher.NextAsync();

        Assert.Equal(2, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0, T0.AddSeconds(2)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(newest, T0.AddSeconds(2), T0.AddSeconds(3)), rig.Writer.Written);
        await UntilAsync(() => _gaps.Recorded.Count == 1);
        var gap = _gaps.Recorded[0];
        Assert.Equal(T0.AddSeconds(3), gap.Start);
        Assert.Equal(second.StartedUtc, gap.End);
    }

    [Fact]
    public async Task An_empty_newest_file_at_a_stop_is_not_indexed()
    {
        await using var rig = ExitRig();
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        var older = rig.Touch(T0);
        var empty = rig.TouchEmpty(T0.AddSeconds(2));
        _clock.Advance(TimeSpan.FromSeconds(3));
        await rig.Supervisor.StopAsync();

        Assert.Equal(new ClosedSegment(older, T0, T0.AddSeconds(2)), Assert.Single(rig.Writer.Written));
        Assert.Equal(0, rig.Writer.CallsFor(empty));
        Assert.Empty(_gaps.Recorded);
    }

    [Fact]
    public async Task A_newest_file_whose_size_cannot_be_read_is_closed_at_the_exit()
    {
        await using var rig = ExitRig(_ => null);
        rig.Supervisor.Start();
        var first = await _launcher.NextAsync();
        var older = rig.Touch(T0);
        var newest = rig.TouchEmpty(T0.AddSeconds(2));
        _clock.Advance(TimeSpan.FromSeconds(3));
        first.Exit(137, null);
        var second = await _launcher.NextAsync();

        Assert.Equal(2, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0, T0.AddSeconds(2)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(newest, T0.AddSeconds(2), T0.AddSeconds(3)), rig.Writer.Written);
        await UntilAsync(() => _gaps.Recorded.Count == 1);
        Assert.Equal(T0.AddSeconds(3), _gaps.Recorded[0].Start);
        Assert.Equal(second.StartedUtc, _gaps.Recorded[0].End);
    }

    [Fact]
    public async Task An_empty_middle_file_while_running_gets_no_row_and_one_unknown_gap_over_its_span()
    {
        await using var rig = new SegmentRig(this);
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        var older = rig.Touch(T0);
        var empty = rig.TouchEmpty(T0.AddSeconds(2));
        rig.Touch(T0.AddSeconds(4));

        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 1 && _gaps.Recorded.Count == 1);
        rig.Tick();
        rig.Tick();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Equal(new ClosedSegment(older, T0, T0.AddSeconds(2)), Assert.Single(rig.Writer.Written));
        Assert.Equal(0, rig.Writer.CallsFor(empty));
        Assert.Equal(
            new Gap(Cam, T0.AddSeconds(2), T0.AddSeconds(4), GapReason.Unknown, "empty segment file " + Path.GetFileName(empty)),
            Assert.Single(_gaps.Recorded));
    }

    [Fact]
    public async Task An_empty_middle_file_whose_gap_write_fails_is_not_retried_nor_indexed()
    {
        await using var rig = new SegmentRig(this);
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        rig.Touch(T0);
        var empty = rig.TouchEmpty(T0.AddSeconds(2));
        rig.Touch(T0.AddSeconds(4));
        _gaps.FailNext = true;

        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 1 && !_gaps.FailNext);
        rig.Tick();
        rig.Tick();
        await Task.Delay(100, TestContext.Current.CancellationToken);

        Assert.Empty(_gaps.Recorded);
        Assert.Equal(0, rig.Writer.CallsFor(empty));
    }

    [Fact]
    public async Task An_empty_non_newest_file_at_a_child_exit_gets_an_unknown_gap_and_the_newest_is_closed_at_the_exit()
    {
        await using var rig = ExitRig();
        rig.Supervisor.Start();
        var first = await _launcher.NextAsync();
        var older = rig.Touch(T0);
        var empty = rig.TouchEmpty(T0.AddSeconds(2));
        var newest = rig.Touch(T0.AddSeconds(4));
        _clock.Advance(TimeSpan.FromSeconds(5));
        first.Exit(137, null);
        var second = await _launcher.NextAsync();

        Assert.Equal(2, rig.Writer.Written.Count);
        Assert.Contains(new ClosedSegment(older, T0, T0.AddSeconds(2)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(newest, T0.AddSeconds(4), T0.AddSeconds(5)), rig.Writer.Written);
        Assert.Equal(0, rig.Writer.CallsFor(empty));
        await UntilAsync(() => _gaps.Recorded.Count == 2);
        Assert.Equal(
            new Gap(Cam, T0.AddSeconds(2), T0.AddSeconds(4), GapReason.Unknown, "empty segment file " + Path.GetFileName(empty)),
            _gaps.Recorded[0]);
        Assert.Equal(GapReason.ProcessExited, _gaps.Recorded[1].Reason);
        Assert.Equal(T0.AddSeconds(5), _gaps.Recorded[1].Start);
        Assert.Equal(second.StartedUtc, _gaps.Recorded[1].End);
    }

    [Fact]
    public async Task A_middle_file_whose_size_cannot_be_read_keeps_its_row_while_running()
    {
        await using var rig = new SegmentRig(this, sizeOf: _ => null);
        rig.Supervisor.Start();
        await _launcher.NextAsync();
        var older = rig.Touch(T0);
        var middle = rig.TouchEmpty(T0.AddSeconds(2));
        rig.Touch(T0.AddSeconds(4));

        rig.Tick();
        await UntilAsync(() => rig.Writer.Written.Count == 2);

        Assert.Contains(new ClosedSegment(older, T0, T0.AddSeconds(2)), rig.Writer.Written);
        Assert.Contains(new ClosedSegment(middle, T0.AddSeconds(2), T0.AddSeconds(4)), rig.Writer.Written);
        Assert.Empty(_gaps.Recorded);
    }

    private sealed record LogEntry(LogLevel Level, string Template, IReadOnlyDictionary<string, object?> Properties);

    private sealed class CapturingLogger : ILogger<CameraRecordingSupervisor>
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries
        {
            get { lock (_entries) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var props = (state as IEnumerable<KeyValuePair<string, object?>>)?.ToDictionary(p => p.Key, p => p.Value)
                ?? new Dictionary<string, object?>();
            var template = props.TryGetValue("{OriginalFormat}", out var t) ? (string)t! : formatter(state, exception);
            lock (_entries) _entries.Add(new LogEntry(logLevel, template, props));
        }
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
