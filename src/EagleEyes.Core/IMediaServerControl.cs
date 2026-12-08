namespace EagleEyes.Core;

/// <summary>
/// The media server seam: controls the RTSP fan-out server (MediaMTX) without exposing its API.
/// </summary>
public interface IMediaServerControl
{
    /// <summary>Registers or updates a stream path pulling from the given source URL.</summary>
    Task AddOrUpdatePathAsync(CameraId camera, Uri sourceUrl, CancellationToken cancellationToken);

    /// <summary>Removes the stream path of the camera, if present.</summary>
    Task RemovePathAsync(CameraId camera, CancellationToken cancellationToken);
}
