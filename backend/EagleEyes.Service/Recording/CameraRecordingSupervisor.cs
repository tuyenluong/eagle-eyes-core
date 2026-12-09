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
    private readonly ISegmentIndexWriter? _segments;
    private readonly string? _segmentFolder;
    private readonly SegmentContainer _container;
    private readonly TimeSpan _pollInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _pollDelay;
    private readonly Func<string, DateTimeOffset?> _lastWriteTimeOf;
    private readonly Func<string, long?> _sizeOf;
    private readonly HashSet<string> _reported = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private CancellationTokenSource? _stop;
    private Task? _loop;
    private DateTimeOffset? _startedUtc;
    private int _started;
    private string? _lastFailure;
    private DateTimeOffset? _lastSegmentClosedUtc;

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
    /// <param name="segments">Where closed segments are indexed, or null to index none.</param>
    /// <param name="segmentFolder">The camera's output folder polled for segment files; needed with <paramref name="segments"/>.</param>
    /// <param name="pollInterval">How often the folder is polled while a child runs; defaults to 5 s.</param>
    /// <param name="pollDelay">Waits out a poll interval; defaults to a delay on <paramref name="timeProvider"/>.</param>
    /// <param name="container">The segment container, which fixes the file extension.</param>
    /// <param name="pidFile">
    /// Where the running child's pid is kept so a later run can kill it if this one dies without
    /// stopping it, or null to keep none.
    /// </param>
    /// <param name="lastWriteTimeOf">
    /// Reads a file's last-write time (UTC), or null when unknown; used to close the segment a previous
    /// run was writing when it died. Defaults to the file system's last-write time.
    /// </param>
    /// <param name="sizeOf">
    /// Reads a file's size in bytes, or null when unknown. A closed file known to be empty gets no index
    /// row: its span is reported as an Unknown gap, except that an empty newest file (when a child exits
    /// or is stopped, or newer than every non-empty leftover in the startup sweep) is simply skipped.
    /// Defaults to the file system's length.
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
        RecordingPidFile? pidFile = null,
        ISegmentIndexWriter? segments = null,
        string? segmentFolder = null,
        TimeSpan? pollInterval = null,
        Func<TimeSpan, CancellationToken, Task>? pollDelay = null,
        SegmentContainer container = SegmentContainer.MpegTs,
        Func<string, DateTimeOffset?>? lastWriteTimeOf = null,
        Func<string, long?>? sizeOf = null)
    {
        _lastWriteTimeOf = lastWriteTimeOf ?? LastWriteTimeOf;
        _sizeOf = sizeOf ?? SizeOf;
        _segments = segments;
        _segmentFolder = segmentFolder;
        _container = container;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(5);
        _pollDelay = pollDelay ?? ((d, ct) => Task.Delay(d, timeProvider, ct));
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

    /// <summary>Read-only health detail: restarts so far, the last failure and the last closed segment.</summary>
    public RecordingDiagnostics Diagnostics
    {
        get
        {
            lock (_gate)
            {
                return new RecordingDiagnostics(Camera, _startedUtc is not null, _startedUtc, Math.Max(0, _started - 1), _lastFailure, _lastSegmentClosedUtc);
            }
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

        // Runs before the first child starts, so no file of the new child can be taken for a leftover.
        try
        {
            if (await SweepLeftoversAsync(stopping).ConfigureAwait(false) is { } leftoverEnd)
            {
                outageStart = leftoverEnd;
                outageReason = GapReason.ServiceDown;
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return;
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
                var startRetry = _backoff.NextDelay(TimeSpan.Zero);
                SetFailure($"start failed: {ex.Message}");
                if (outageStart is null)
                {
                    outageStart = _time.GetUtcNow();
                    outageReason = GapReason.StartFailed;
                    outageDetail = $"start failed: {ex.Message}";
                    LogGapOpened(outageStart.Value, outageReason, null, outageDetail, startRetry);
                }
                if (!await WaitAsync(startRetry, stopping).ConfigureAwait(false)) return;
                continue;
            }

            await using (child.ConfigureAwait(false))
            {
                SetStarted(child.StartedUtc);
                lock (_gate) _started++;
                if (child.ProcessId is { } pid) _pidFile?.Write(pid);
                try
                {
                    if (outageStart is { } start)
                    {
                        await ReportGapAsync(start, child.StartedUtc, outageReason, outageDetail, stopping).ConfigureAwait(false);
                        outageStart = null;
                        outageDetail = null;
                    }

                    using var pollStop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    var poller = PollAsync(pollStop.Token);
                    RecordingProcessExit exit;
                    try
                    {
                        exit = await child.Exited.WaitAsync(stopping).ConfigureAwait(false);
                    }
                    finally
                    {
                        await pollStop.CancelAsync().ConfigureAwait(false);
                        await poller.ConfigureAwait(false);
                    }
                    var exitedAt = _time.GetUtcNow();
                    var dataEnd = await ScanAsync(exitedAt, CancellationToken.None).ConfigureAwait(false);
                    SetStarted(null);
                    outageStart = dataEnd ?? exitedAt;
                    outageReason = Classify(exit);
                    outageDetail = Describe(exit);
                    SetFailure(outageDetail);
                    delay = _backoff.NextDelay(exitedAt - child.StartedUtc);
                    LogGapOpened(outageStart.Value, outageReason, exit.ExitCode, outageDetail, delay);
                }
                catch (OperationCanceledException) when (stopping.IsCancellationRequested)
                {
                    await child.KillAsync(CancellationToken.None).ConfigureAwait(false);
                    await ScanAsync(_time.GetUtcNow(), CancellationToken.None).ConfigureAwait(false);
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

    private async Task PollAsync(CancellationToken token)
    {
        if (_segments is null || _segmentFolder is null) return;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await _pollDelay(_pollInterval, token).ConfigureAwait(false);
                await ScanAsync(null, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    // The file's creation (birth) time, or null when the file is gone or the time cannot be read.
    // A missing file reads as the file-time epoch rather than throwing, so that is treated as unknown.
    private static DateTimeOffset? CreationTimeOf(string path)
    {
        try
        {
            var created = File.GetCreationTimeUtc(path);
            if (created <= DateTime.FromFileTimeUtc(0)) return null;
            return new DateTimeOffset(DateTime.SpecifyKind(created, DateTimeKind.Utc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // The file's last-write time, or null when the file is gone or the time cannot be read.
    private static DateTimeOffset? LastWriteTimeOf(string path)
    {
        try
        {
            var written = File.GetLastWriteTimeUtc(path);
            if (written <= DateTime.FromFileTimeUtc(0)) return null;
            return new DateTimeOffset(DateTime.SpecifyKind(written, DateTimeKind.Utc));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // The file's size in bytes, or null when the file is gone or the size cannot be read.
    private static long? SizeOf(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // Indexes the segment files a previous run left in the folder. The newest was still being written
    // when that run ended, so it closes at its last-write time. Returns that time, which is when
    // recording stopped, or null when there was no leftover or its time is unknown.
    // An empty leftover holds no video. One newer than the newest non-empty leftover is dropped before
    // closing (when it is the newest, its last-write time is its creation time), so the newest non-empty
    // leftover closes at its own last-write time instead. One older than that stays in the input, so the
    // file before it ends at its start rather than absorbing its time; it gets no row, and its span is
    // reported once as an Unknown gap. A file whose size cannot be read is kept and indexed. When every
    // leftover is empty, no row is written and the newest empty file's last-write time is returned, the
    // last moment the previous run was seen.
    private async Task<DateTimeOffset?> SweepLeftoversAsync(CancellationToken token)
    {
        if (_segments is null || _segmentFolder is null) return null;
        List<(string Path, DateTimeOffset Stamp)> leftovers = [];
        HashSet<string> empty = new(StringComparer.Ordinal);
        DateTimeOffset? newestEnd;
        IReadOnlyList<ClosedSegment> closed;
        try
        {
            if (!Directory.Exists(_segmentFolder)) return null;
            foreach (var file in Directory.EnumerateFiles(_segmentFolder))
            {
                if (SegmentCloseDetector.TryParseStart(file, _container, out var stamp)) leftovers.Add((file, stamp));
            }

            if (leftovers.Count == 0) return null;
            foreach (var leftover in leftovers)
            {
                if (_sizeOf(leftover.Path) == 0) empty.Add(leftover.Path);
            }

            var nonEmpty = leftovers.Where(l => !empty.Contains(l.Path)).ToList();
            if (nonEmpty.Count == 0)
            {
                foreach (var (path, _) in leftovers)
                {
                    _logger.LogWarning("Skipping empty leftover segment {Path} for camera {Camera}", path, Camera);
                }

                newestEnd = _lastWriteTimeOf(leftovers.MaxBy(l => l.Stamp).Path);
                closed = [];
            }
            else
            {
                var newest = nonEmpty.MaxBy(l => l.Stamp);
                List<(string Path, DateTimeOffset Stamp)> kept = [];
                foreach (var leftover in leftovers)
                {
                    if (!empty.Contains(leftover.Path) || leftover.Stamp < newest.Stamp)
                    {
                        kept.Add(leftover);
                    }
                    else
                    {
                        _logger.LogWarning("Skipping empty leftover segment {Path} for camera {Camera}", leftover.Path, Camera);
                    }
                }

                newestEnd = _lastWriteTimeOf(newest.Path);
                closed = SegmentCloseDetector.Detect(kept.Select(l => l.Path), _container, newestEnd, CreationTimeOf);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not list the leftover segments for camera {Camera}", Camera);
            return null;
        }
        finally
        {
            // A later scan must never close a leftover: it would end the newest at the new child's first
            // file, across the outage.
            foreach (var (path, _) in leftovers) _reported.Add(path);
        }

        foreach (var segment in closed)
        {
            if (empty.Contains(segment.Path))
            {
                await ReportEmptySegmentAsync(segment, token).ConfigureAwait(false);
                continue;
            }

            try
            {
                await _segments.RecordClosedAsync(Camera, segment, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                _logger.LogError(ex, "Could not index leftover segment {Path} for camera {Camera}", segment.Path, Camera);
            }
        }

        return newestEnd;
    }

    // Reports each newly closed segment once. A writer failure is logged; it is retried on the next scan.
    // At a final scan (exitedAt set) the newest file is closed at exitedAt, unless it is known to be
    // empty: the child opened it but wrote nothing, so it is never written and the older file still ends
    // at its start. Any other closed file known to be empty gets no row, since a row would claim video
    // that does not exist; its span is reported once as an Unknown gap instead, and is not retried when
    // that write fails. A size that cannot be read keeps the row. Returns where recorded data ended: the
    // skipped newest file's start, otherwise exitedAt.
    private async Task<DateTimeOffset?> ScanAsync(DateTimeOffset? exitedAt, CancellationToken token)
    {
        if (_segments is null || _segmentFolder is null) return exitedAt;
        IReadOnlyList<ClosedSegment> closed;
        DateTimeOffset? newestStamp = null;
        try
        {
            if (!Directory.Exists(_segmentFolder)) return exitedAt;
            var files = Directory.EnumerateFiles(_segmentFolder).ToList();
            closed = SegmentCloseDetector.Detect(files, _container, exitedAt, CreationTimeOf);
            if (exitedAt is not null) newestStamp = NewestStampOf(files);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not list the segment folder for camera {Camera}", Camera);
            return exitedAt;
        }

        var dataEnd = exitedAt;
        foreach (var segment in closed)
        {
            if (_reported.Contains(segment.Path)) continue;
            var isEmpty = _sizeOf(segment.Path) == 0;
            if (isEmpty
                && newestStamp is { } newest
                && SegmentCloseDetector.TryParseStart(segment.Path, _container, out var stamp)
                && stamp == newest)
            {
                _logger.LogWarning("Skipping empty last segment {Path} for camera {Camera}", segment.Path, Camera);
                _reported.Add(segment.Path);
                dataEnd = segment.StartedAt;
                continue;
            }

            if (isEmpty)
            {
                await ReportEmptySegmentAsync(segment, token).ConfigureAwait(false);
                _reported.Add(segment.Path);
                continue;
            }

            try
            {
                await _segments.RecordClosedAsync(Camera, segment, token).ConfigureAwait(false);
                _reported.Add(segment.Path);
                lock (_gate)
                {
                    if (_lastSegmentClosedUtc is null || segment.EndedAt > _lastSegmentClosedUtc) _lastSegmentClosedUtc = segment.EndedAt;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
            {
                _logger.LogError(ex, "Could not index segment {Path} for camera {Camera}", segment.Path, Camera);
            }
        }

        return dataEnd;
    }

    // The newest segment stamp among the files, or null when none is a segment. A closed segment with
    // this stamp can only be the one Detect closed at the exit instant.
    private DateTimeOffset? NewestStampOf(IEnumerable<string> files)
    {
        DateTimeOffset? newest = null;
        foreach (var file in files)
        {
            if (SegmentCloseDetector.TryParseStart(file, _container, out var stamp) && (newest is null || stamp > newest)) newest = stamp;
        }

        return newest;
    }

    // The one warning per gap: written when the gap opens (the first exit or start failure of an
    // outage), never again for the retries inside the same outage. Structured so the log can be
    // searched by Camera, Reason and GapStart.
    private void LogGapOpened(DateTimeOffset gapStart, GapReason reason, int? exitCode, string? detail, TimeSpan retryIn) =>
        _logger.LogWarning(
            "Recording gap opened for camera {Camera}: reason {Reason}, gap started {GapStart}, exit code {ExitCode}, detail {Detail}; restarting in {Delay}",
            Camera, reason, gapStart, exitCode, detail, retryIn);

    // The stderr texts below were produced with FFmpeg 8.1.2 against an unreachable RTSP URL:
    // "Connection refused", "Operation timed out" and "Failed to resolve hostname".
    private static readonly string[] UnreachableMarkers =
    [
        "Connection refused",
        "timed out",
        "Failed to resolve hostname",
        "No route to host",
        "Network is unreachable",
    ];

    /// <summary>
    /// ProcessExited unless the last stderr line says the source could not be reached, which is
    /// CameraUnreachable. A process that was killed writes no such line.
    /// </summary>
    internal static GapReason Classify(RecordingProcessExit exit) =>
        exit.LastErrorLine is { } line
        && UnreachableMarkers.Any(m => line.Contains(m, StringComparison.OrdinalIgnoreCase))
            ? GapReason.CameraUnreachable
            : GapReason.ProcessExited;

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

    // A closed segment file that is empty holds no video, so its span is a gap rather than a row. The
    // detail carries the file name only, never the folder.
    private async Task ReportEmptySegmentAsync(ClosedSegment segment, CancellationToken token)
    {
        var name = Path.GetFileName(segment.Path);
        _logger.LogWarning(
            "Segment {Name} for camera {Camera} is empty; recording {Start} to {End} as a gap",
            name, Camera, segment.StartedAt, segment.EndedAt);
        await ReportGapAsync(segment.StartedAt, segment.EndedAt, GapReason.Unknown, $"empty segment file {name}", token)
            .ConfigureAwait(false);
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

    private void SetFailure(string detail)
    {
        lock (_gate) _lastFailure = detail;
    }

    private void SetStarted(DateTimeOffset? startedUtc)
    {
        lock (_gate) _startedUtc = startedUtc;
    }
}
