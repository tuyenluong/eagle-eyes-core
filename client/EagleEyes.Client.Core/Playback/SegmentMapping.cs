namespace EagleEyes.Client.Core.Playback;

/// <summary>Builds <see cref="RecordedSegment"/> values from the plain values of a server segment.</summary>
public static class SegmentMapping
{
    /// <summary>
    /// A server segment starts at stream position zero of its file, so the anchor is (start, 0) with a
    /// duration of end - start. Returns null for a segment with no positive length or no id; it carries
    /// no video and must not reach the picker.
    /// </summary>
    public static RecordedSegment? ToRecordedSegment(string? id, DateTimeOffset startUtc, DateTimeOffset endUtc)
    {
        if (string.IsNullOrEmpty(id) || endUtc <= startUtc)
        {
            return null;
        }

        var start = startUtc.ToUniversalTime();
        var end = endUtc.ToUniversalTime();
        return new RecordedSegment(id, new TimeRange(start, end), new RecordingAnchor(start, TimeSpan.Zero, end - start));
    }
}
