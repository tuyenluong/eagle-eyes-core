using System.Threading.Channels;
using EagleEyes.Core;
using EagleEyes.Service.Cameras;

namespace EagleEyes.Service.Recording;

/// <summary>
/// Records every enabled camera from host start, and stops every FFmpeg child at host stop rather
/// than at container disposal, which comes later.
/// </summary>
/// <remarks>
/// With a camera source that signals changes (<see cref="ICameraChangeNotifier"/>), the recorded set follows
/// the list while running: an added camera is started, a removed or disabled one is stopped through the
/// recorder, the same path as host stop, and an unchanged camera is left alone. Reactions run one at a time
/// on one loop, and signals that arrive during a pass collapse into one more pass, so quick changes cannot race.
/// </remarks>
/// <remarks>
/// The recorder is resolved only when recording is enabled: resolving it validates the options, and
/// an empty output root, the default, must not stop the rest of the host from starting.
/// </remarks>
public sealed class RecordingHostedService : IHostedService, IDisposable
{
    private readonly bool _enabled;
    private readonly Func<IRecorder> _recorderFactory;
    private readonly ICameraSource _cameras;
    private readonly ILogger<RecordingHostedService> _logger;
    private readonly CancellationTokenSource _stopping = new();
    private readonly HashSet<CameraId> _started = [];
    private readonly Lock _gate = new();
    private IRecorder? _recorder;
    private Task _starting = Task.CompletedTask;
    private Task _following = Task.CompletedTask;
    private readonly ICameraChangeNotifier? _changes;
    // Capacity one and drop-on-full: a pending signal already means "re-read the list once more".
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private int _resyncs;

    /// <summary>Creates the service.</summary>
    /// <param name="enabled">The value of <see cref="RecordingOptions.Enabled"/>.</param>
    /// <param name="recorderFactory">Resolves the recorder; called only when <paramref name="enabled"/> is true.</param>
    /// <param name="cameras">The camera list.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="changes">Change signal of the camera list; null when the list cannot change while running.</param>
    public RecordingHostedService(bool enabled, Func<IRecorder> recorderFactory, ICameraSource cameras, ILogger<RecordingHostedService> logger,
        ICameraChangeNotifier? changes = null)
    {
        ArgumentNullException.ThrowIfNull(recorderFactory);
        ArgumentNullException.ThrowIfNull(cameras);
        ArgumentNullException.ThrowIfNull(logger);
        _enabled = enabled;
        _recorderFactory = recorderFactory;
        _cameras = cameras;
        _logger = logger;
        _changes = changes;
    }

    /// <summary>Number of change passes finished. For tests.</summary>
    internal int Resyncs => Volatile.Read(ref _resyncs);

    /// <summary>Completes once every start attempt made at host start has finished. For tests.</summary>
    internal Task Starting => _starting;

    /// <inheritdoc />
    /// <remarks>
    /// Resolves the recorder here, so invalid options fail the host start; the camera starts run in
    /// the background so a slow camera list does not hold the host up.
    /// </remarks>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_enabled)
        {
            _logger.LogWarning(
                "Recording is off: {Section}:Enabled is false, so no camera is recorded. Set it to true together with an absolute {Section}:OutputRoot to record.",
                RecordingOptions.SectionName, RecordingOptions.SectionName);
            return Task.CompletedTask;
        }

        var recorder = _recorderFactory();
        _recorder = recorder;
        _starting = Task.Run(() => StartAllAsync(recorder, _stopping.Token), CancellationToken.None);
        if (_changes is not null)
        {
            _changes.Changed += OnCamerasChanged;
            _following = Task.Run(() => FollowAsync(recorder, _stopping.Token), CancellationToken.None);
        }
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var recorder = _recorder;
        if (recorder is null) return;

        if (_changes is not null) _changes.Changed -= OnCamerasChanged;
        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _starting.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The starts were cancelled by the stop; what did start is stopped below.
        }
        try
        {
            await _following.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // As above: a pass cut short by the stop; what it started is in _started and is stopped below.
        }

        var cameras = new HashSet<CameraId>();
        lock (_gate)
        {
            cameras.UnionWith(_started);
        }

        try
        {
            foreach (var status in await recorder.GetStatusAsync(cancellationToken).ConfigureAwait(false))
            {
                cameras.Add(status.Camera);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not read the recorder status at stop; stopping the cameras this service started");
        }

        // Concurrent, so one slow child does not use up the stop timeout of the others. The recorder
        // finishes a kill it has begun even when the token fires, so no child is left half-stopped.
        await Task.WhenAll(cameras.Select(c => StopOneAsync(recorder, c, cancellationToken))).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Dispose() => _stopping.Dispose();

    private async Task StartAllAsync(IRecorder recorder, CancellationToken cancellationToken)
    {
        IReadOnlyList<CameraInfo> cameras;
        try
        {
            cameras = await _cameras.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not list the cameras; nothing is recorded until the service restarts");
            return;
        }

        foreach (var camera in cameras)
        {
            if (!IsRecorded(camera)) continue;
            cancellationToken.ThrowIfCancellationRequested();

            var id = new CameraId(camera.Id);
            try
            {
                await recorder.StartAsync(id, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    _started.Add(id);
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Could not start recording camera {Camera}", id);
            }
        }
    }

    // VMS and Hybrid are recorded here (Hybrid 24/7 for now); an NVR camera is recorded by the NVR only.
    private static bool IsRecorded(CameraInfo camera) =>
        camera.Enabled && !string.IsNullOrWhiteSpace(camera.Id) && camera.Mode != RecordingMode.NVR;

    private void OnCamerasChanged(object? sender, EventArgs e) => _changed.Writer.TryWrite(true);

    private async Task FollowAsync(IRecorder recorder, CancellationToken cancellationToken)
    {
        // The first pass must see what the host-start pass started, or it would start those cameras twice.
        try
        {
            await _starting.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (await _changed.Reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
        {
            _changed.Reader.TryRead(out _);
            await ResyncAsync(recorder, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _resyncs);
        }
    }

    private async Task ResyncAsync(IRecorder recorder, CancellationToken cancellationToken)
    {
        IReadOnlyList<CameraInfo> cameras;
        try
        {
            cameras = await _cameras.ListAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Could not list the cameras after a change; the recorded set is unchanged until the next change");
            return;
        }

        var wanted = cameras.Where(IsRecorded).Select(c => new CameraId(c.Id)).ToHashSet();
        CameraId[] running;
        lock (_gate)
        {
            running = [.. _started];
        }

        // One camera failing to stop or start must not keep the others from following the list.
        foreach (var camera in running.Where(c => !wanted.Contains(c)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await recorder.StopAsync(camera, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    _started.Remove(camera);
                }
                _logger.LogInformation("Stopped recording camera {Camera}: no longer in the camera list or not recorded by the VMS", camera);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                // Kept in the started set, so the next change or host stop tries again.
                _logger.LogError(ex, "Could not stop recording removed camera {Camera}", camera);
            }
        }

        foreach (var camera in wanted.Where(c => !running.Contains(c)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await recorder.StartAsync(camera, cancellationToken).ConfigureAwait(false);
                lock (_gate)
                {
                    _started.Add(camera);
                }
                _logger.LogInformation("Started recording camera {Camera}: added to the camera list", camera);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(ex, "Could not start recording camera {Camera}", camera);
            }
        }
    }

    private async Task StopOneAsync(IRecorder recorder, CameraId camera, CancellationToken cancellationToken)
    {
        try
        {
            await recorder.StopAsync(camera, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not stop recording camera {Camera}", camera);
        }
    }
}
