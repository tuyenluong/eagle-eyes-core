namespace EagleEyes.Service.Clips;

/// <summary>One recorded segment of a camera, as the planner needs it.</summary>
/// <param name="Path">The segment file.</param>
/// <param name="StartedAt">The wall-clock start of the segment.</param>
/// <param name="EndedAt">The wall-clock end, or null while the segment is still being written.</param>
public sealed record ClipSegment(string Path, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);

/// <summary>One file a clip is cut from, with the in and out point as offsets from <see cref="StartedAt"/>.</summary>
/// <param name="Path">The segment file.</param>
/// <param name="StartedAt">The segment's wall-clock start.</param>
/// <param name="In">Offset of the in point.</param>
/// <param name="Out">Offset of the out point.</param>
/// <param name="ToEnd">True when the out point is the end of the file, so no out point need be set.</param>
public sealed record ClipPlanEntry(string Path, DateTimeOffset StartedAt, TimeSpan In, TimeSpan Out, bool ToEnd);

/// <summary>Why no clip can be planned.</summary>
public enum ClipUnavailableReason
{
    /// <summary>No footage covers any part of the window.</summary>
    NoFootage,

    /// <summary>Footage covers part of the window: a hole between segments, or the window runs past either end.</summary>
    PartialFootage,

    /// <summary>A segment the window needs is no longer on disk.</summary>
    FileMissing,
}

/// <summary>The outcome of planning: a plan or a reason.</summary>
public sealed record ClipPlanResult
{
    private ClipPlanResult() { }

    /// <summary>The ordered files to cut from, or null when not available.</summary>
    public IReadOnlyList<ClipPlanEntry>? Entries { get; private init; }

    /// <summary>The reason, or null when a plan exists.</summary>
    public ClipUnavailableReason? Reason { get; private init; }

    /// <summary>The window start.</summary>
    public DateTimeOffset WindowStart { get; private init; }

    /// <summary>The window end.</summary>
    public DateTimeOffset WindowEnd { get; private init; }

    /// <summary>True when a plan exists.</summary>
    public bool IsAvailable => Entries is not null;

    internal static ClipPlanResult Plan(IReadOnlyList<ClipPlanEntry> entries, DateTimeOffset start, DateTimeOffset end) =>
        new() { Entries = entries, WindowStart = start, WindowEnd = end };

    internal static ClipPlanResult NotAvailable(ClipUnavailableReason reason, DateTimeOffset start, DateTimeOffset end) =>
        new() { Reason = reason, WindowStart = start, WindowEnd = end };
}

/// <summary>Plans which segment files an event clip is cut from. Pure: the disk is reached through a callback.</summary>
public static class ClipPlanner
{
    /// <summary>The largest gap between one segment's end and the next one's start that still counts as continuous.</summary>
    public static readonly TimeSpan DefaultGapTolerance = TimeSpan.FromSeconds(1);

    /// <summary>Plans the clip for the window from <paramref name="pre"/> before to <paramref name="post"/> after the event.</summary>
    /// <param name="segments">The segment rows of one camera, in any order. Rows still open are ignored.</param>
    /// <param name="eventTime">The event time.</param>
    /// <param name="pre">Seconds of footage wanted before the event.</param>
    /// <param name="post">Seconds of footage wanted after the event.</param>
    /// <param name="fileExists">Tells whether a segment file is on disk.</param>
    /// <param name="gapTolerance">Gap allowed between segments; defaults to <see cref="DefaultGapTolerance"/>.</param>
    /// <returns>The plan or the reason there is none.</returns>
    public static ClipPlanResult Plan(
        IEnumerable<ClipSegment> segments,
        DateTimeOffset eventTime,
        TimeSpan pre,
        TimeSpan post,
        Func<string, bool> fileExists,
        TimeSpan? gapTolerance = null)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(fileExists);
        if (pre < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(pre));
        if (post < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(post));
        var tolerance = gapTolerance ?? DefaultGapTolerance;
        var start = eventTime - pre;
        var end = eventTime + post;

        var hit = segments
            .Where(s => s.EndedAt is not null && s.EndedAt > start && s.StartedAt < end)
            .OrderBy(s => s.StartedAt)
            .ToList();
        if (hit.Count == 0) return ClipPlanResult.NotAvailable(ClipUnavailableReason.NoFootage, start, end);

        if (hit[0].StartedAt - start > tolerance || end - hit[^1].EndedAt!.Value > tolerance)
            return ClipPlanResult.NotAvailable(ClipUnavailableReason.PartialFootage, start, end);
        for (var i = 1; i < hit.Count; i++)
        {
            if (hit[i].StartedAt - hit[i - 1].EndedAt!.Value > tolerance)
                return ClipPlanResult.NotAvailable(ClipUnavailableReason.PartialFootage, start, end);
        }

        if (hit.Any(s => !fileExists(s.Path)))
            return ClipPlanResult.NotAvailable(ClipUnavailableReason.FileMissing, start, end);

        var entries = new List<ClipPlanEntry>();
        foreach (var s in hit)
        {
            var length = s.EndedAt!.Value - s.StartedAt;
            var inPoint = Max(TimeSpan.Zero, start - s.StartedAt);
            var outPoint = Min(length, end - s.StartedAt);
            entries.Add(new ClipPlanEntry(s.Path, s.StartedAt, inPoint, outPoint, outPoint >= length));
        }

        return ClipPlanResult.Plan(entries, start, end);
    }

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
