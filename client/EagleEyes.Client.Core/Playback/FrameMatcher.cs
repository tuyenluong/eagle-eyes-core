namespace EagleEyes.Client.Core.Playback;

/// <summary>
/// Timebase of a decoded stream: one PTS unit lasts <see cref="Numerator"/> / <see cref="Denominator"/>
/// seconds, for example 1/90000 for RTP video.
/// </summary>
public readonly record struct Timebase
{
    public Timebase(long numerator, long denominator)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(numerator);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(denominator);
        Numerator = numerator;
        Denominator = denominator;
    }

    public long Numerator { get; }
    public long Denominator { get; }

    /// <summary>The 90 kHz clock RTP uses for video.</summary>
    public static Timebase Rtp90kHz { get; } = new(1, 90_000);

    /// <summary>Converts a PTS in this timebase to a duration, rounded to the nearest tick.</summary>
    public TimeSpan ToTimeSpan(long pts) =>
        TimeSpan.FromTicks((long)DivRound((Int128)pts * Numerator * TimeSpan.TicksPerSecond, (Int128)Denominator));

    /// <summary>Converts a duration to the nearest PTS in this timebase.</summary>
    public long FromTimeSpan(TimeSpan time) =>
        (long)DivRound((Int128)time.Ticks * Denominator, (Int128)Numerator * TimeSpan.TicksPerSecond);

    private static Int128 DivRound(Int128 value, Int128 divisor)
    {
        // Round half away from zero; divisor is always positive here.
        var half = divisor / 2;
        return value >= 0 ? (value + half) / divisor : -((-value + half) / divisor);
    }
}

/// <summary>The decoded frame an overlay belongs to.</summary>
/// <param name="Index">Position in the frame list passed to the matcher.</param>
/// <param name="FramePts">The frame's PTS in the stream's timebase.</param>
/// <param name="IsExact">True when the event's PTS rounds to exactly this frame's PTS.</param>
public readonly record struct FrameMatch(int Index, long FramePts, bool IsExact);

/// <summary>
/// Picks the frame an event's overlay is drawn on, by PTS only (D16). The contract's <c>pts</c> is
/// a <c>google.protobuf.Duration</c> offset from the start of the stream, so it arrives here as a
/// <see cref="TimeSpan"/> and is converted into the decoder's timebase; nothing here reads a clock.
/// </summary>
public static class FrameMatcher
{
    /// <summary>
    /// Returns the frame whose PTS equals the event's, else the nearest frame no further away than
    /// half a frame interval, else null (the overlay is not drawn). A tie exactly halfway between
    /// two frames goes to the earlier one, because that is the frame on screen at that instant.
    /// </summary>
    /// <param name="framePts">Decoded frame PTS values, sorted ascending, in <paramref name="timebase"/> units.</param>
    /// <param name="timebase">Timebase of <paramref name="framePts"/>.</param>
    /// <param name="eventPts">The event's <c>pts</c>.</param>
    /// <param name="frameInterval">
    /// Nominal frame interval in timebase units. When null it is estimated as the median gap
    /// between consecutive frames, which ignores the odd dropped frame. With a single frame and
    /// no interval only an exact match is accepted.
    /// </param>
    public static FrameMatch? Match(
        IReadOnlyList<long> framePts,
        Timebase timebase,
        TimeSpan eventPts,
        long? frameInterval = null)
    {
        ArgumentNullException.ThrowIfNull(framePts);
        if (framePts.Count == 0)
        {
            return null;
        }

        var target = timebase.FromTimeSpan(eventPts);
        var interval = frameInterval ?? EstimateInterval(framePts);

        var insertAt = LowerBound(framePts, target);
        if (insertAt < framePts.Count && framePts[insertAt] == target)
        {
            return new FrameMatch(insertAt, target, IsExact: true);
        }

        // Candidates: the last frame before the target and the first frame after it.
        int? best = null;
        Int128 bestDistance = 0;
        if (insertAt > 0)
        {
            best = insertAt - 1;
            bestDistance = (Int128)target - framePts[insertAt - 1];
        }

        if (insertAt < framePts.Count)
        {
            var after = (Int128)framePts[insertAt] - target;
            if (best is null || after < bestDistance)
            {
                best = insertAt;
                bestDistance = after;
            }
        }

        // Within tolerance means distance <= interval / 2, compared doubled to stay in integers.
        if (best is not { } index || interval <= 0 || bestDistance * 2 > interval)
        {
            return null;
        }

        return new FrameMatch(index, framePts[index], IsExact: false);
    }

    /// <summary>Median gap between consecutive frames, or 0 when there are fewer than two.</summary>
    public static long EstimateInterval(IReadOnlyList<long> framePts)
    {
        ArgumentNullException.ThrowIfNull(framePts);
        if (framePts.Count < 2)
        {
            return 0;
        }

        var gaps = new long[framePts.Count - 1];
        for (var i = 1; i < framePts.Count; i++)
        {
            gaps[i - 1] = framePts[i] - framePts[i - 1];
        }

        Array.Sort(gaps);
        return gaps[gaps.Length / 2];
    }

    private static int LowerBound(IReadOnlyList<long> sorted, long value)
    {
        int lo = 0, hi = sorted.Count;
        while (lo < hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (sorted[mid] < value)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid;
            }
        }

        return lo;
    }
}

/// <summary>
/// Ties a recording to frame time: at <see cref="TsUtc"/> the recording's stream was at
/// <see cref="Pts"/>. Usually the segment's start.
/// </summary>
/// <param name="TsUtc">Frame time of the anchor frame.</param>
/// <param name="Pts">Stream position of the anchor frame, as an offset from the start of the stream.</param>
/// <param name="Duration">Length of the recording from the anchor, when known; seeks past it fail.</param>
public readonly record struct RecordingAnchor(DateTimeOffset TsUtc, TimeSpan Pts, TimeSpan? Duration = null);

/// <summary>Maps an event's <c>ts_utc</c> to a seek position inside a recording.</summary>
public static class SeekMapper
{
    /// <summary>
    /// The stream position of <paramref name="tsUtc"/> in the recording, computed only from the
    /// recording's anchor, so the viewing PC's clock and timezone never enter. Null when the
    /// instant is before the anchor or past the recording's known duration.
    /// </summary>
    public static TimeSpan? ToSeekPosition(DateTimeOffset tsUtc, RecordingAnchor anchor)
    {
        var offset = tsUtc.UtcDateTime - anchor.TsUtc.UtcDateTime;
        if (offset < TimeSpan.Zero || (anchor.Duration is { } duration && offset > duration))
        {
            return null;
        }

        return anchor.Pts + offset;
    }
}
