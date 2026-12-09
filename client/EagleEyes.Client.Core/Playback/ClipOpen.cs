namespace EagleEyes.Client.Core.Playback;

/// <summary>One recorded segment of a single camera: a half-open <see cref="Range"/> and the anchor that maps frame time to stream position.</summary>
public sealed record RecordedSegment(string Id, TimeRange Range, RecordingAnchor Anchor);

/// <summary>Outcome of opening the clip behind an event. The UI shows a message for the non-Available cases, never a black frame.</summary>
public abstract record ClipOpenResult
{
    private ClipOpenResult() { }

    /// <summary>Footage exists; play <paramref name="Segment"/> from <paramref name="SeekOffset"/>.</summary>
    public sealed record Available(RecordedSegment Segment, TimeSpan SeekOffset) : ClipOpenResult;

    /// <summary>The segment is known but its file is missing (retention or disk loss).</summary>
    public sealed record ClipGone(RecordedSegment? Segment) : ClipOpenResult;

    /// <summary>Nothing was recorded at that instant (gap, or outside all segments).</summary>
    public sealed record NoFootage : ClipOpenResult;

    /// <summary>The camera is not known to the server.</summary>
    public sealed record UnknownCamera : ClipOpenResult;
}

/// <summary>Picks the segment covering an instant and produces the seek position.</summary>
public static class SegmentPicker
{
    /// <summary>
    /// Segment with Start &lt;= ts &lt; End (the server's [start, end) rule, so a segment's end
    /// instant belongs to the next one). If segments overlap, the latest-starting one wins.
    /// Returns NoFootage in a gap, outside all segments, or when the anchor cannot map the instant.
    /// </summary>
    public static ClipOpenResult Pick(IEnumerable<RecordedSegment> segments, DateTimeOffset tsUtc)
    {
        ArgumentNullException.ThrowIfNull(segments);
        var ts = tsUtc.ToUniversalTime();

        RecordedSegment? best = null;
        foreach (var s in segments)
        {
            if (s is null || s.Range.End <= s.Range.Start)
            {
                continue;
            }

            if (s.Range.Start.UtcDateTime <= ts.UtcDateTime && ts.UtcDateTime < s.Range.End.UtcDateTime &&
                (best is null || s.Range.Start > best.Range.Start))
            {
                best = s;
            }
        }

        if (best is null || SeekMapper.ToSeekPosition(ts, best.Anchor) is not { } seek)
        {
            return new ClipOpenResult.NoFootage();
        }

        return new ClipOpenResult.Available(best, seek);
    }

    /// <summary>
    /// Applies the server's 404 reason to a pick: "file-missing" turns an Available pick into
    /// ClipGone, "no-footage" and "unknown-camera" override it. Unrecognised or null reasons keep
    /// the pick unchanged.
    /// </summary>
    public static ClipOpenResult ApplyServerReason(ClipOpenResult pick, string? reason)
    {
        ArgumentNullException.ThrowIfNull(pick);
        return reason switch
        {
            "file-missing" => new ClipOpenResult.ClipGone((pick as ClipOpenResult.Available)?.Segment),
            "no-footage" => new ClipOpenResult.NoFootage(),
            "unknown-camera" => new ClipOpenResult.UnknownCamera(),
            _ => pick,
        };
    }

    /// <summary>Maps a bare server 404 reason to a state; null for an unrecognised reason.</summary>
    public static ClipOpenResult? FromServerReason(string? reason) => reason switch
    {
        "file-missing" => new ClipOpenResult.ClipGone(null),
        "no-footage" => new ClipOpenResult.NoFootage(),
        "unknown-camera" => new ClipOpenResult.UnknownCamera(),
        _ => null,
    };
}
