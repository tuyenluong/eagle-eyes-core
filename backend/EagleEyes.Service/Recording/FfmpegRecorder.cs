using EagleEyes.Core;
using EagleEyes.Service.Cameras;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Recording;

/// <summary>
/// Seam S4 over FFmpeg: one <see cref="CameraRecordingSupervisor"/>, and so one FFmpeg process, per
/// camera, reading the camera's MediaMTX path and writing segments with <c>-c copy</c> (D4).
/// </summary>
/// <remarks>
/// Disposing the recorder stops every supervisor and waits for each child to be gone, so the service
/// shutting down never leaves a process recording. A child left behind by a run that died without
/// stopping is found through its <see cref="RecordingPidFile"/> and killed before a new one starts.
/// </remarks>
public sealed class FfmpegRecorder : IRecorder, IRecordingDiagnostics, IAsyncDisposable
{
    private readonly ICameraSource _cameras;
    private readonly IRecordingProcessLauncher _launcher;
    private readonly IRecordingGapSink _gaps;
    private readonly RecordingOptions _options;
    private readonly ILoggerFactory _loggers;
    private readonly ILogger<FfmpegRecorder> _logger;
    private readonly TimeProvider _time;
    private readonly Func<TimeSpan, CancellationToken, Task>? _delay;
    private readonly IRecordingProcessInspector _inspector;
    private readonly ISegmentIndexWriter? _segments;
    private readonly Func<TimeSpan, CancellationToken, Task>? _pollDelay;
    private readonly Lock _gate = new();
    private readonly Dictionary<CameraId, CameraRecordingSupervisor> _supervisors = [];
    private bool _disposed;

    /// <summary>Creates the recorder. It records nothing until <see cref="StartAsync"/>.</summary>
    /// <param name="cameras">Where a camera's MediaMTX path name is looked up.</param>
    /// <param name="launcher">Starts the FFmpeg processes.</param>
    /// <param name="gaps">Where outages are reported.</param>
    /// <param name="options">The recording options. Read once; they are validated on first read.</param>
    /// <param name="loggers">The logger factory.</param>
    /// <param name="timeProvider">The clock.</param>
    public FfmpegRecorder(
        ICameraSource cameras,
        IRecordingProcessLauncher launcher,
        IRecordingGapSink gaps,
        IOptions<RecordingOptions> options,
        ILoggerFactory loggers,
        TimeProvider timeProvider)
        : this(cameras, launcher, gaps, options, loggers, timeProvider, (Func<TimeSpan, CancellationToken, Task>?)null)
    {
    }

    /// <summary>Creates the recorder that also indexes each closed segment.</summary>
    /// <param name="cameras">Where a camera's MediaMTX path name is looked up.</param>
    /// <param name="launcher">Starts the FFmpeg processes.</param>
    /// <param name="gaps">Where outages are reported.</param>
    /// <param name="options">The recording options.</param>
    /// <param name="loggers">The logger factory.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="segments">Where closed segments are indexed.</param>
    public FfmpegRecorder(
        ICameraSource cameras,
        IRecordingProcessLauncher launcher,
        IRecordingGapSink gaps,
        IOptions<RecordingOptions> options,
        ILoggerFactory loggers,
        TimeProvider timeProvider,
        ISegmentIndexWriter segments)
        : this(cameras, launcher, gaps, options, loggers, timeProvider, null, null, segments)
    {
    }

    /// <summary>Creates the recorder with a replaceable backoff wait, for tests.</summary>
    /// <param name="cameras">Where a camera's MediaMTX path name is looked up.</param>
    /// <param name="launcher">Starts the FFmpeg processes.</param>
    /// <param name="gaps">Where outages are reported.</param>
    /// <param name="options">The recording options.</param>
    /// <param name="loggers">The logger factory.</param>
    /// <param name="timeProvider">The clock.</param>
    /// <param name="delay">Waits out a restart backoff, or null for a delay on <paramref name="timeProvider"/>.</param>
    /// <param name="inspector">Finds and kills a process a previous run left recording, or null for the real one.</param>
    internal FfmpegRecorder(
        ICameraSource cameras,
        IRecordingProcessLauncher launcher,
        IRecordingGapSink gaps,
        IOptions<RecordingOptions> options,
        ILoggerFactory loggers,
        TimeProvider timeProvider,
        Func<TimeSpan, CancellationToken, Task>? delay,
        IRecordingProcessInspector? inspector = null,
        ISegmentIndexWriter? segments = null,
        Func<TimeSpan, CancellationToken, Task>? pollDelay = null)
    {
        _segments = segments;
        _pollDelay = pollDelay;
        ArgumentNullException.ThrowIfNull(options);
        _cameras = cameras ?? throw new ArgumentNullException(nameof(cameras));
        _launcher = launcher ?? throw new ArgumentNullException(nameof(launcher));
        _gaps = gaps ?? throw new ArgumentNullException(nameof(gaps));
        _options = options.Value;
        _loggers = loggers ?? throw new ArgumentNullException(nameof(loggers));
        _logger = loggers.CreateLogger<FfmpegRecorder>();
        _time = timeProvider ?? throw new ArgumentNullException(nameof(timeProvider));
        _delay = delay;
        _inspector = inspector ?? OsRecordingProcessInspector.Instance;

        var problems = RecordingOptionsValidator.Problems(_options);
        if (problems.Count > 0)
        {
            throw new OptionsValidationException(RecordingOptions.SectionName, typeof(RecordingOptions), problems);
        }
    }

    /// <inheritdoc />
    public SeamVersion Version => new(IRecorder.CurrentVersion);

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The camera is unknown or disabled, so MediaMTX has no path for it.</exception>
    /// <exception cref="ObjectDisposedException">The recorder has been disposed.</exception>
    public async Task StartAsync(CameraId camera, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed), this);
        lock (_gate)
        {
            if (_supervisors.ContainsKey(camera)) return;
        }

        var info = await FindAsync(camera, cancellationToken).ConfigureAwait(false);
        var arguments = FfmpegRecordingArguments.Build(
            new FfmpegRecordingOptions(camera, _options.SourceUrl(info.StreamPath), _options.OutputRoot)
            {
                SegmentLength = _options.SegmentLength,
                RtspTimeout = TimeSpan.FromSeconds(_options.RtspTimeoutSeconds),
            });

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_supervisors.ContainsKey(camera)) return;

            var folder = Path.Combine(_options.OutputRoot, camera.Value);
            Directory.CreateDirectory(folder);
            var supervisorLogger = _loggers.CreateLogger<CameraRecordingSupervisor>();
            var supervisor = new CameraRecordingSupervisor(
                camera,
                _launcher,
                _options.FfmpegPath,
                arguments,
                RestartBackoff.CreateDefault(),
                _gaps,
                supervisorLogger,
                _time,
                _delay,
                FfmpegRecordingArguments.ChildEnvironment,
                RecordingPidFile.ForFolder(folder, _inspector, supervisorLogger),
                _segments,
                folder,
                null,
                _pollDelay);
            _supervisors.Add(camera, supervisor);
            supervisor.Start();
        }

        _logger.LogInformation("Recording camera {Camera} from MediaMTX path {Path}", camera, info.StreamPath);
    }

    /// <inheritdoc />
    public async Task StopAsync(CameraId camera, CancellationToken cancellationToken)
    {
        CameraRecordingSupervisor? supervisor;
        lock (_gate)
        {
            if (!_supervisors.Remove(camera, out supervisor)) return;
        }

        // The stop is not cancelled with the call: a half-stopped supervisor could leave a child running.
        await supervisor.StopAsync().ConfigureAwait(false);
        _logger.LogInformation("Stopped recording camera {Camera}", camera);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<RecorderStatus>> GetStatusAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<RecorderStatus> statuses;
        lock (_gate)
        {
            statuses = _supervisors.Values.Select(s => s.Status).OrderBy(s => s.Camera.Value, StringComparer.Ordinal).ToList();
        }

        return Task.FromResult(statuses);
    }

    /// <inheritdoc />
    public IReadOnlyList<RecordingDiagnostics> GetDiagnostics()
    {
        lock (_gate)
        {
            return _supervisors.Values.Select(s => s.Diagnostics).OrderBy(d => d.Camera.Value, StringComparer.Ordinal).ToList();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        List<CameraRecordingSupervisor> all;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            all = [.. _supervisors.Values];
            _supervisors.Clear();
        }

        await Task.WhenAll(all.Select(s => s.StopAsync())).ConfigureAwait(false);
    }

    private async Task<CameraInfo> FindAsync(CameraId camera, CancellationToken cancellationToken)
    {
        var cameras = await _cameras.ListAsync(cancellationToken).ConfigureAwait(false);
        var info = cameras.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Id) && new CameraId(c.Id) == camera)
            ?? throw new InvalidOperationException($"Camera '{camera}' is not configured, so it cannot be recorded.");
        if (!info.Enabled)
        {
            throw new InvalidOperationException($"Camera '{camera}' is disabled, so MediaMTX has no path to record it from.");
        }

        if (string.IsNullOrWhiteSpace(info.StreamPath))
        {
            throw new InvalidOperationException($"Camera '{camera}' has no StreamPath, so it has no MediaMTX path to record it from.");
        }

        return info;
    }
}
