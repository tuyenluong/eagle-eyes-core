namespace EagleEyes.Service.Recording;

/// <summary>One closed segment as the index knows it: its real wall-clock start and its length.</summary>
/// <param name="Start">Wall-clock time the segment opened, not a time read from the segment list.</param>
/// <param name="Duration">Length of the segment. Must not be negative.</param>
public readonly record struct SegmentSpan(DateTimeOffset Start, TimeSpan Duration)
{
    /// <summary>Wall-clock time the segment ends.</summary>
    public DateTimeOffset End => Start + Duration;
}

/// <summary>An interval with no recording in it.</summary>
/// <param name="Start">First instant not covered.</param>
/// <param name="End">First instant covered again, or the end of the asked window.</param>
public readonly record struct RecordingGap(DateTimeOffset Start, DateTimeOffset End)
{
    /// <summary>Length of the gap.</summary>
    public TimeSpan Duration => End - Start;
}

/// <summary>
/// Finds the holes in a camera's recording. A gap is data: the timeline draws it and the index
/// stores it, so footage that is missing is visible instead of silently absent.
/// </summary>
public static class RecordingTimeline
{
    /// <summary>
    /// Returns every interval of <paramref name="from"/> to <paramref name="to"/> that no segment
    /// covers, longer than <paramref name="tolerance"/>, in time order.
    /// </summary>
    /// <param name="segments">Closed segments of one camera, in any order. Overlaps are allowed.</param>
    /// <param name="from">Start of the window to check.</param>
    /// <param name="to">End of the window to check. Must not be before <paramref name="from"/>.</param>
    /// <param name="tolerance">
    /// Largest hole that is still treated as continuous. Segment starts are stamped from the wall
    /// clock when a file opens, so two back-to-back segments can miss each other by a few
    /// milliseconds of scheduling jitter; that is not lost footage. Keep it well under one keyframe
    /// interval, or a lost GOP disappears from the index.
    /// </param>
    /// <returns>The gaps. An empty list means the window is fully covered.</returns>
    public static IReadOnlyList<RecordingGap> FindGaps(
        IEnumerable<SegmentSpan> segments, DateTimeOffset from, DateTimeOffset to, TimeSpan tolerance)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (to < from) throw new ArgumentOutOfRangeException(nameof(to), "The window ends before it starts.");
        if (tolerance < TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(tolerance));

        var ordered = segments.ToList();
        foreach (var s in ordered)
            if (s.Duration < TimeSpan.Zero)
                throw new ArgumentException($"A segment starting at {s.Start:O} has a negative duration.", nameof(segments));
        ordered.Sort((a, b) => a.Start.CompareTo(b.Start));

        var gaps = new List<RecordingGap>();
        var coveredUntil = from;
        foreach (var s in ordered)
        {
            if (s.End <= coveredUntil) continue;
            if (s.Start >= to) break;
            if (s.Start - coveredUntil > tolerance)
                gaps.Add(new RecordingGap(coveredUntil, s.Start));
            if (s.End > coveredUntil) coveredUntil = s.End;
        }

        if (to - coveredUntil > tolerance)
            gaps.Add(new RecordingGap(coveredUntil, to));
        return gaps;
    }
}
