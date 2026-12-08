namespace EagleEyes.Core;

/// <summary>
/// Seam S3, the media server: adds and removes MediaMTX paths over its REST API, without letting
/// MediaMTX's own config schema reach the rest of the system.
/// </summary>
/// <remarks>
/// One puller per camera (D3): MediaMTX pulls the camera, and everything else, including the AI
/// server, pulls from MediaMTX. Seam S3 also says "VMS Service re-reconciles paths on reconnect",
/// which is why <see cref="ListPathsAsync"/> exists: reconciliation needs to know what is actually
/// configured, not what we believe we configured.
/// </remarks>
public interface IMediaServerControl : ISeam
{
    /// <summary>The version of this seam contract that this build speaks.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Registers or updates the path a camera's video is served on.</summary>
    /// <param name="camera">The camera, whose id is also the path name.</param>
    /// <param name="sourceUrl">The RTSP URL on the camera that MediaMTX pulls.</param>
    /// <param name="sourceOnDemand">
    /// True to pull only while something is reading the path, which is the <c>sourceOnDemand</c>
    /// setting named in seam S3; false to pull continuously, which is what 24/7 recording needs.
    /// </param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the media server has accepted the path.</returns>
    Task AddOrUpdatePathAsync(
        CameraId camera,
        Uri sourceUrl,
        bool sourceOnDemand,
        CancellationToken cancellationToken);

    /// <summary>Removes the camera's path, if it is there.</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>A task that completes when the path is gone.</returns>
    Task RemovePathAsync(CameraId camera, CancellationToken cancellationToken);

    /// <summary>
    /// Lists the paths the media server currently has, so they can be reconciled against the
    /// configuration after a restart or a reconnect.
    /// </summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Every configured path, whether it is up or down.</returns>
    Task<IReadOnlyList<MediaServerPath>> ListPathsAsync(CancellationToken cancellationToken);
}

/// <summary>One path as the media server reports it.</summary>
/// <param name="Name">The path name, which is the camera's stream path.</param>
/// <param name="SourceUrl">The URL the media server is pulling, or null when it does not say.</param>
/// <param name="Ready">
/// True when the path is actually carrying video. False is how "the path reports down" in seam S1
/// becomes visible to us.
/// </param>
public sealed record MediaServerPath(string Name, Uri? SourceUrl, bool Ready);
