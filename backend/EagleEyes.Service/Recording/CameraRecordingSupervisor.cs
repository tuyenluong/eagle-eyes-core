using EagleEyes.Core;
using EagleEyes.Data;

namespace EagleEyes.Service.Recording;

/// <summary>Where the supervisor writes the outages it observed.</summary>
public interface IRecordingGapSink
{
    /// <summary>Records one span with no recording for a camera.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="start">When recording stopped.</param>
    /// <param name="end">When recording resumed. Always after <paramref name="start"/>.</param>
    /// <param name="reason">Why recording stopped.</param>
    /// <param name="detail">What was known about the cause, or null.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes once the gap is stored.</returns>
    Task RecordAsync(
        CameraId camera,
        DateTimeOffset start,
        DateTimeOffset end,
        GapReason reason,
        string? detail,
        CancellationToken cancellationToken);
}

/// <summary>
/// Keeps one camera's recording process alive: restarts it after it dies, waiting out a
/// <see cref="RestartBackoff"/>, and reports each outage as one gap.
/// </summary>
/// <remarks>
/// A gap runs from the instant the process was seen to exit to the instant the next process
/// started. A requested stop is not an outage and is never reported. The child is killed on every
/// path out of the loop, so a stopped supervisor never leaves a process recording.
/// </remarks>
public sealed class CameraRecordingSupervisor : IAsyncDisposable
{
    private readonly IRecordingProcessLauncher _launcher;
    private readonly string _fileName;
    private readonly IReadOnlyList<string> _arguments;
    private readonly IReadOnlyDictionary<string, string>? _environment;
    private readonly RestartBackoff _backoff;
    private readonly IRecordingGapSink _gaps;
    private readonly ILogger _logger;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly RecordingPidFile? _pidFile;
    private readonly Lock _gate = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private DateTimeOffset? _startedUtc;

    /// <summary>Creates a supervisor. It does nothing until <see cref="Start"/>.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="launcher">Starts the recording process.</param>
    /// <param name="fileName">The recording executable.</param>
    /// <param name="arguments">Its arguments.</param>
    /// <param name="backoff">The restart policy, owned by this supervisor from now on.</param>
    /// <param name="gaps">Where outages are reported.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="delay">Waits out a backoff; defaults to a delay on <paramref name="timeProvider"/>.</param>
    /// <param name="environment">Extra environment variables for the process, or null for none.</param>
    /// <param name="pidFile">
    /// Where the running child's pid is kept so a later run can kill it if this one dies without
    /// stopping it, or null to keep none.
    /// </param>
    public CameraRecordingSupervisor(
        CameraId camera,
        IRecordingProcessLauncher launcher,
        string fileName,
        IReadOnlyList<string> arguments,
        RestartBackoff backoff,
        IRecordingGapSink gaps,
        ILogger<CameraRecordingSupervisor> logger,
        TimeProvider timeProvider,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        IReadOnlyDictionary<string, string>? environment = null,
        RecordingPidFile? pidFile = null)
    {
        Camera = camera;
        _launcher = launcher;
        _fileName = fileName;
        _arguments = arguments;
        _environment = environment;
        _backoff = backoff;
        _gaps = gaps;
        _logger = logger;
        _time = timeProvider;
        _delay = delay ?? ((d, ct) => Task.Delay(d, timeProvider, ct));
        _pidFile = pidFile;
    }

    /// <summary>The camera this supervisor records.</summary>
    public CameraId Camera { get; }

    /// <summary>What the supervisor is doing right now.</summary>
    public RecorderStatus Status
    {
        get
        {
            DateTimeOffset? started;
            lock (_gate) started = _startedUtc;
            return new RecorderStatus(Camera, started is not null, started);
        }
    }

    /// <summary>Starts supervising. Does nothing if already started.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_loop is not null) return;
            _stop = new CancellationTokenSource();
            var token = _stop.Token;
            _loop = Task.Run(() => RunAsync(token), CancellationToken.None);
        }
    }

    /// <summary>Stops supervising, kills the process and waits for it to be gone. Does nothing if not started.</summary>
    /// <returns>A task that completes once no process is running.</returns>
    public async Task StopAsync()
    {
        Task? loop;
        CancellationTokenSource? stop;
        lock (_gate)
        {
            loop = _loop;
            stop = _stop;
            _loop = null;
            _stop = null;
        }

        if (loop is null || stop is null) return;
        await stop.CancelAsync().ConfigureAwait(false);
        try
        {
            await loop.ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task RunAsync(CancellationToken stopping)
    {
        DateTimeOffset? outageStart = null;
        string? outageDetail = null;
        var outageReason = GapReason.ProcessExited;

        // A child a previous run left recording must be gone before this one starts a second.
        if (_pidFile is not null)
        {
            try
            {
                await _pidFile.ReclaimAsync(stopping).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }

        while (!stopping.IsCancellationRequested)
        {
            IRecordingProcess child;
            TimeSpan delay;
            try
            {
                child = _environment is null
                    ? _launcher.Start(Camera, _fileName, _arguments)
                    : _launcher.Start(Camera, _fileName, _arguments, _environment);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Could not start the recording process for camera {Camera}", Camera);
                if (outageStart is null)
                {
                    outageStart = _time.GetUtcNow();
                    outageReason = GapReason.StartFailed;
                    outageDetail = $"start failed: {ex.Message}";
                }
                if (!await WaitAsync(_backoff.NextDelay(TimeSpan.Zero), stopping).ConfigureAwait(false)) return;
                continue;
            }

            await using (child.ConfigureAwait(false))
            {
                SetStarted(child.StartedUtc);
                if (child.ProcessId is { } pid) _pidFile?.Write(pid);
                try
                {
                    if (outageStart is { } start)
                    {
                        await ReportGapAsync(start, child.StartedUtc, outageReason, outageDetail, stopping).ConfigureAwait(false);
                        outageStart = null;
                        outageDetail = null;
                    }

                    var exit = await child.Exited.WaitAsync(stopping).ConfigureAwait(false);
                    var exitedAt = _time.GetUtcNow();
                    SetStarted(null);
                    outageStart = exitedAt;
                    outageReason = GapReason.ProcessExited;
                    outageDetail = Describe(exit);
                    delay = _backoff.NextDelay(exitedAt - child.StartedUtc);
                    _logger.LogWarning(
                        "Recording process for camera {Camera} exited ({Detail}); restarting in {Delay}",
                        Camera, outageDetail, delay);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    await child.KillAsync(CancellationToken.None).ConfigureAwait(false);
                    SetStarted(null);
                    return;
                }
                finally
                {
                    _pidFile?.Delete();
                }
            }

            if (!await WaitAsync(delay, stopping).ConfigureAwait(false)) return;
        }
    }

    private static string Describe(RecordingProcessExit exit) =>
        exit.LastErrorLine is { } line ? $"exit code {exit.ExitCode}: {line}" : $"exit code {exit.ExitCode}";

    private async Task<bool> WaitAsync(TimeSpan delay, CancellationToken stopping)
    {
        try
        {
            await _delay(delay, stopping).ConfigureAwait(false);
            return !stopping.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return false;
        }
    }

    private async Task ReportGapAsync(DateTimeOffset start, DateTimeOffset end, GapReason reason, string? detail, CancellationToken stopping)
    {
        // The database refuses a gap whose end is not after its start.
        if (end <= start) return;
        try
        {
            await _gaps.RecordAsync(Camera, start, end, reason, detail, stopping).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not record the recording gap for camera {Camera} from {Start} to {End}", Camera, start, end);
        }
    }

    private void SetStarted(DateTimeOffset? startedUtc)
    {
        lock (_gate) _startedUtc = startedUtc;
    }
}
