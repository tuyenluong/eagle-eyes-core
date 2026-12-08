namespace EagleEyes.Core;

/// <summary>
/// Seam S4, the recorder: continuous recording of a camera, one process per camera, pulling from
/// MediaMTX and writing segments with <c>-c copy</c> (D4).
/// </summary>
/// <remarks>
/// Seam S4 says "VMS Service notices the dead process and restarts it; the gap is recorded", which
/// is the whole reason <see cref="GetStatusAsync"/> is on this interface: a recorder that cannot be
/// asked whether it is alive cannot be supervised, and a silent gap in 24/7 footage is found out by
/// the customer. Indexing the segments that come out is seam S5 and belongs to another component.
/// </remarks>
public interface IRecorder : ISeam
{
    /// <summary>The version of this seam contract that this build speaks.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Starts recording the camera. Does nothing if it is already recording.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="cancellationToken">Cancels the call, not the recording.</param>
    /// <returns>A task that completes once the recording is running.</returns>
    Task StartAsync(CameraId camera, CancellationToken cancellationToken);

    /// <summary>Stops recording the camera. Does nothing if it is not recording.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes once the recording has stopped.</returns>
    Task StopAsync(CameraId camera, CancellationToken cancellationToken);

    /// <summary>Reports what is recording right now, so a dead process can be noticed and restarted.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>One entry per camera the recorder has been asked to record.</returns>
    Task<IReadOnlyList<RecorderStatus>> GetStatusAsync(CancellationToken cancellationToken);
}

/// <summary>What the recorder is doing for one camera.</summary>
/// <param name="Camera">The camera.</param>
/// <param name="Running">True while the recording process is alive and writing.</param>
/// <param name="StartedUtc">
/// When the current recording started, or null when it is not running. A start time that keeps
/// moving is a process that keeps dying.
/// </param>
public sealed record RecorderStatus(CameraId Camera, bool Running, DateTimeOffset? StartedUtc);
