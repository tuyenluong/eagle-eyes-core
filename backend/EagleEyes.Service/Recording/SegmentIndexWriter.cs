using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EagleEyes.Service.Recording;

/// <summary>Records one index row for each segment file once it has closed.</summary>
public interface ISegmentIndexWriter
{
    /// <summary>
    /// Writes the row for a closed segment. Reporting the same file again writes nothing.
    /// </summary>
    /// <returns>True when a row was inserted, false when the file was already indexed.</returns>
    Task<bool> RecordClosedAsync(CameraId camera, ClosedSegment segment, CancellationToken cancellationToken);
}

/// <summary>
/// Inserts <c>recording_segments</c> rows through a short-lived context per write.
/// </summary>
/// <remarks>
/// Rows are written at close, so <c>ended_at</c> is never null. <c>frame_count</c> comes from the
/// frame counter, and is null when there is none or it cannot count; a failed count never stops the row
/// from being written. <c>size_bytes</c> is the file length at close,
/// or 0 when the file is no longer there. An unknown camera is refused by the foreign key and the
/// exception propagates.
/// </remarks>
public sealed class DbSegmentIndexWriter(
    DbContextOptions<EagleEyesDbContext> options,
    ILogger<DbSegmentIndexWriter> logger,
    ISegmentFrameCounter? frames = null)
    : ISegmentIndexWriter
{
    /// <inheritdoc />
    public async Task<bool> RecordClosedAsync(CameraId camera, ClosedSegment segment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var started = EagleEyesDbContext.ToStoredPrecision(segment.StartedAt);
        var ended = EagleEyesDbContext.ToStoredPrecision(segment.EndedAt);

        await using var db = new EagleEyesDbContext(options);
        var exists = await db.RecordingSegments
            .AnyAsync(s => s.CameraId == camera.Value && s.Path == segment.Path, cancellationToken)
            .ConfigureAwait(false);
        if (exists)
        {
            return false;
        }

        var frameCount = await CountFramesAsync(segment.Path, cancellationToken).ConfigureAwait(false);
        db.RecordingSegments.Add(new RecordingSegment
        {
            CameraId = camera.Value,
            Path = segment.Path,
            StartedAt = started,
            EndedAt = ended,
            SizeBytes = File.Exists(segment.Path) ? new FileInfo(segment.Path).Length : 0,
            FrameCount = frameCount,
            StartClock = SegmentStartClock.Wall,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        logger.LogDebug("Indexed segment {Path} for camera {Camera}", segment.Path, camera);
        return true;
    }

    private async Task<long?> CountFramesAsync(string path, CancellationToken cancellationToken)
    {
        if (frames is null) return null;
        try
        {
            return await frames.CountFramesAsync(path, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Frame count failed for segment {Path}; indexing it without one", path);
            return null;
        }
    }
}
