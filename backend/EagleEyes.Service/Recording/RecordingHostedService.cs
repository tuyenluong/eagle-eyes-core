using EagleEyes.Core;
using EagleEyes.Service.Cameras;

namespace EagleEyes.Service.Recording;

/// <summary>
/// Records every enabled camera from host start, and stops every FFmpeg child at host stop rather
/// than at container disposal, which comes later.
/// </summary>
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

    /// <summary>Creates the service.</summary>
    /// <param name="enabled">The value of <see cref="RecordingOptions.Enabled"/>.</param>
    /// <param name="recorderFactory">Resolves the recorder; called only when <paramref name="enabled"/> is true.</param>
    /// <param name="cameras">The camera list.</param>
    /// <param name="logger">The logger.</param>
    public RecordingHostedService(bool enabled, Func<IRecorder> recorderFactory, ICameraSource cameras, ILogger<RecordingHostedService> logger)
    {
        ArgumentNullException.ThrowIfNull(recorderFactory);
        ArgumentNullException.ThrowIfNull(cameras);
        ArgumentNullException.ThrowIfNull(logger);
        _enabled = enabled;
        _recorderFactory = recorderFactory;
        _cameras = cameras;
        _logger = logger;
    }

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
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var recorder = _recorder;
        if (recorder is null) return;

        await _stopping.CancelAsync().ConfigureAwait(false);
        try
        {
            await _starting.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The starts were cancelled by the stop; what did start is stopped below.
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
            if (!camera.Enabled || string.IsNullOrWhiteSpace(camera.Id)) continue;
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
