namespace EagleEyes.Core;

/// <summary>
/// The recorder seam: starts and stops continuous recording of a camera stream.
/// </summary>
public interface IRecorder
{
    /// <summary>Starts recording the camera. Has no effect if it is already recording.</summary>
    Task StartAsync(CameraId camera, CancellationToken cancellationToken);

    /// <summary>Stops recording the camera. Has no effect if it is not recording.</summary>
    Task StopAsync(CameraId camera, CancellationToken cancellationToken);
}
