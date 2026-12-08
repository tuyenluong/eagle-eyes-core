namespace EagleEyes.Service.Cameras;

/// <summary>A camera as the service sees it, independent of storage and of the gRPC contract.</summary>
/// <param name="Id">Stable camera identifier.</param>
/// <param name="DisplayName">Human-readable name.</param>
/// <param name="StreamPath">Media server (MediaMTX) path, for example "cam01".</param>
/// <param name="Enabled">Whether the camera is active.</param>
/// <param name="SourceUrl">RTSP URL on the camera, WITHOUT credentials; null when not wired to the media server.</param>
/// <param name="SourceOnDemand">Pull only while read. False for main streams, which are recorded 24/7.</param>
public sealed record CameraInfo(string Id, string DisplayName, string StreamPath, bool Enabled, Uri? SourceUrl = null, bool SourceOnDemand = false);

/// <summary>
/// Source of the camera list. The POC reads configuration; a later card replaces the
/// registration with a database-backed implementation (see <c>AddCameraSource</c> in Program).
/// </summary>
public interface ICameraSource
{
    /// <summary>Returns all known cameras, enabled or not.</summary>
    Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken);
}
