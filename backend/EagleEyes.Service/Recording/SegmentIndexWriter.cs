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
/// Rows are written at close, so <c>ended_at</c> is never null. <c>frame_count</c> stays null: counting
/// frames needs ffprobe, which this writer does not run. <c>size_bytes</c> is the file length at close,
/// or 0 when the file is no longer there. An unknown camera is refused by the foreign key and the
/// exception propagates.
/// </remarks>
public sealed class DbSegmentIndexWriter(DbContextOptions<EagleEyesDbContext> options, ILogger<DbSegmentIndexWriter> logger)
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

        db.RecordingSegments.Add(new RecordingSegment
        {
            CameraId = camera.Value,
            Path = segment.Path,
            StartedAt = started,
            EndedAt = ended,
            SizeBytes = File.Exists(segment.Path) ? new FileInfo(segment.Path).Length : 0,
            FrameCount = null,
            StartClock = SegmentStartClock.Wall,
        });
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        logger.LogDebug("Indexed segment {Path} for camera {Camera}", segment.Path, camera);
        return true;
    }
}
