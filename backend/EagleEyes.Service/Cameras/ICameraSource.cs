using EagleEyes.Core;

namespace EagleEyes.Service.Cameras;

/// <summary>A camera as the service sees it, independent of storage and of the gRPC contract.</summary>
/// <param name="Id">Stable camera identifier.</param>
/// <param name="DisplayName">Human-readable name.</param>
/// <param name="StreamPath">Media server (MediaMTX) path, for example "cam01".</param>
/// <param name="Enabled">Whether the camera is active.</param>
/// <param name="SourceUrl">RTSP URL on the camera, WITHOUT credentials; null when not wired to the media server.</param>
/// <param name="Mode">Effective recording mode: the camera override, else the site default, else VMS.</param>
/// <param name="ModeOverride">The per-camera override; null when the camera follows its site.</param>
/// <param name="SourceOnDemand">Pull only while read. False for main streams, which are recorded 24/7.</param>
public sealed record CameraInfo(string Id, string DisplayName, string StreamPath, bool Enabled, Uri? SourceUrl = null, bool SourceOnDemand = false,
    RecordingMode Mode = RecordingMode.VMS, RecordingMode? ModeOverride = null);

/// <summary>
/// Source of the camera list. The POC reads configuration; a later card replaces the
/// registration with a database-backed implementation (see <c>AddCameraSource</c> in Program).
/// </summary>
public interface ICameraSource
{
    /// <summary>Returns all known cameras, enabled or not.</summary>
    Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken);
}

/// <summary>Outcome of a camera write that can be refused for a reason the caller can act on.</summary>
public enum CameraWriteResult
{
    /// <summary>The write was applied.</summary>
    Ok,
    /// <summary>The id or stream path is already used (a removed camera still reserves both).</summary>
    Duplicate,
    /// <summary>No active camera has that id.</summary>
    NotFound,
}

/// <summary>Writes to the camera list. Implemented only by the database-backed source.</summary>
public interface ICameraStore
{
    /// <summary>Adds a camera; <see cref="CameraWriteResult.Duplicate"/> when the id or stream path is taken.</summary>
    Task<CameraWriteResult> AddAsync(CameraInfo camera, CancellationToken cancellationToken);

    /// <summary>
    /// Removes a camera. Deleted when nothing references it; otherwise marked removed so segments, gaps, events
    /// and clips stay until retention removes them.
    /// </summary>
    Task<CameraWriteResult> RemoveAsync(string id, CancellationToken cancellationToken);

    /// <summary>Sets (or with null clears) a camera's recording mode override.</summary>
    Task<CameraWriteResult> SetModeOverrideAsync(string id, RecordingMode? modeOverride, CancellationToken cancellationToken);

    /// <summary>Sets a site's default recording mode; <see cref="CameraWriteResult.NotFound"/> when the site does not exist.</summary>
    Task<CameraWriteResult> SetSiteModeAsync(string siteId, RecordingMode mode, CancellationToken cancellationToken);
}

/// <summary>
/// Raised by a camera source whose list can change while the service runs, after the change is committed.
/// Only the database-backed source implements it; the configuration source never changes at run time.
/// </summary>
/// <remarks>
/// The event carries no payload: a listener re-reads <see cref="ICameraSource.ListAsync"/> and diffs, so a
/// missed or coalesced signal still converges. Handlers run on the writer's thread and must not block or throw.
/// </remarks>
public interface ICameraChangeNotifier
{
    /// <summary>Raised after a committed add, remove or recording mode change.</summary>
    event EventHandler? Changed;
}
