using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Service.Playback;

/// <summary>
/// Reads of the recorder's segment index. The half-open [start, end) rule lives here once, for the
/// playback endpoint and for the segment-listing RPC.
/// </summary>
public static class SegmentIndex
{
    /// <summary>
    /// Closed segments of a camera covering an instant (Start &lt;= t &lt; End), latest start first.
    /// A segment still being written has no end and is never returned.
    /// </summary>
    public static IQueryable<RecordingSegment> Covering(EagleEyesDbContext db, string cameraId, DateTimeOffset instant) =>
        db.RecordingSegments.AsNoTracking()
            .Where(s => s.CameraId == cameraId && s.EndedAt != null && s.StartedAt <= instant && s.EndedAt > instant)
            .OrderByDescending(s => s.StartedAt);

    /// <summary>
    /// Closed segments of a camera that overlap the window [from, to), start ascending. A segment
    /// overlaps when Start &lt; to and End &gt; from, so a segment ending exactly at <paramref name="from"/>
    /// is out, matching "End belongs to the next segment".
    /// </summary>
    public static IQueryable<RecordingSegment> Overlapping(EagleEyesDbContext db, string cameraId, DateTimeOffset from, DateTimeOffset to) =>
        db.RecordingSegments.AsNoTracking()
            .Where(s => s.CameraId == cameraId && s.EndedAt != null && s.StartedAt < to && s.EndedAt > from)
            .OrderBy(s => s.StartedAt).ThenBy(s => s.RecordingSegmentId);
}
