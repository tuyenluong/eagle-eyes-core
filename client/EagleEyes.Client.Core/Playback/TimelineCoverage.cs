namespace EagleEyes.Client.Core.Playback;

/// <summary>Half-open range of frame time, [<see cref="Start"/>, <see cref="End"/>).</summary>
public readonly record struct TimeRange(DateTimeOffset Start, DateTimeOffset End)
{
    public TimeSpan Duration => End - Start;

    public static TimeRange FromDuration(DateTimeOffset start, TimeSpan duration) => new(start, start + duration);
}

/// <summary>Turns recording segments into covered ranges and gaps for the playback timeline.</summary>
public static class TimelineCoverage
{
    /// <summary>
    /// Merges segments into sorted, non-overlapping covered ranges. Segments that overlap, touch, or
    /// are separated by no more than <paramref name="joinTolerance"/> become one range. Segments
    /// with no positive length carry no video and are ignored. Results are in UTC.
    /// </summary>
    public static IReadOnlyList<TimeRange> Merge(IEnumerable<TimeRange> segments, TimeSpan joinTolerance)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentOutOfRangeException.ThrowIfLessThan(joinTolerance, TimeSpan.Zero);

        var ordered = segments
            .Where(s => s.End > s.Start)
            .Select(s => new TimeRange(s.Start.ToUniversalTime(), s.End.ToUniversalTime()))
            .OrderBy(s => s.Start)
            .ToList();

        var merged = new List<TimeRange>(ordered.Count);
        foreach (var segment in ordered)
        {
            if (merged.Count > 0 && segment.Start - merged[^1].End <= joinTolerance)
            {
                var last = merged[^1];
                merged[^1] = last with { End = segment.End > last.End ? segment.End : last.End };
            }
            else
            {
                merged.Add(segment);
            }
        }

        return merged;
    }

    /// <summary>
    /// The parts of <paramref name="window"/> with no recording. A gap no longer than
    /// <paramref name="joinTolerance"/> is jitter, not missing video, and is not reported,
    /// including at the window's edges.
    /// </summary>
    public static IReadOnlyList<TimeRange> Gaps(IEnumerable<TimeRange> segments, TimeRange window, TimeSpan joinTolerance)
    {
        var gaps = new List<TimeRange>();
        if (window.End <= window.Start)
        {
            return gaps;
        }

        var cursor = window.Start.ToUniversalTime();
        var windowEnd = window.End.ToUniversalTime();
        foreach (var covered in Merge(segments, joinTolerance))
        {
            if (covered.End <= cursor)
            {
                continue;
            }

            if (covered.Start >= windowEnd)
            {
                break;
            }

            AddGap(gaps, cursor, covered.Start, joinTolerance);
            if (covered.End > cursor)
            {
                cursor = covered.End;
            }

            if (cursor >= windowEnd)
            {
                return gaps;
            }
        }

        AddGap(gaps, cursor, windowEnd, joinTolerance);
        return gaps;
    }

    private static void AddGap(List<TimeRange> gaps, DateTimeOffset start, DateTimeOffset end, TimeSpan joinTolerance)
    {
        if (end - start > joinTolerance)
        {
            gaps.Add(new TimeRange(start, end));
        }
    }
}
