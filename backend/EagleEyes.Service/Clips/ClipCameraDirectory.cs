using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Service.Clips;

/// <summary>What clip extraction needs to know about a camera to choose a source.</summary>
/// <param name="EffectiveMode">The camera's effective recording mode (camera override, else site mode).</param>
/// <param name="NvrChannel">The NVR's channel id for the camera.</param>
public sealed record ClipCameraInfo(RecordingMode EffectiveMode, string NvrChannel);

/// <summary>Looks a camera up for clip extraction.</summary>
public interface IClipCameraDirectory
{
    /// <summary>The camera, or null when it is unknown.</summary>
    Task<ClipCameraInfo?> GetAsync(string cameraId, CancellationToken cancellationToken);
}

/// <summary>The database implementation of <see cref="IClipCameraDirectory"/>.</summary>
public sealed class DbClipCameraDirectory(DbContextOptions<EagleEyesDbContext> options) : IClipCameraDirectory
{
    /// <inheritdoc />
    public async Task<ClipCameraInfo?> GetAsync(string cameraId, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var row = await db.Cameras.AsNoTracking().Where(c => c.CameraId == cameraId)
            .Select(c => new { c.RecordingModeOverride, SiteMode = c.Site!.RecordingMode })
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        if (row is null) return null;

        // Proposal: the schema has no camera-to-NVR-channel mapping yet, so the camera id stands in for the channel id.
        return new ClipCameraInfo(RecordingModes.Effective(row.RecordingModeOverride, row.SiteMode), cameraId);
    }
}
