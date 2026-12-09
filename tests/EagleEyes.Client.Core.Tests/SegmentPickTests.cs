using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Core.Tests;

public class SegmentPickTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static RecordedSegment Seg(string id, int startSec, int endSec, int ptsSec = 0) =>
        new(id, new TimeRange(T0.AddSeconds(startSec), T0.AddSeconds(endSec)),
            new RecordingAnchor(T0.AddSeconds(startSec), TimeSpan.FromSeconds(ptsSec), TimeSpan.FromSeconds(endSec - startSec)));

    [Fact]
    public void Picks_covering_segment_and_seek_offset()
    {
        var r = SegmentPicker.Pick([Seg("a", 0, 60), Seg("b", 60, 120, 1000)], T0.AddSeconds(90));
        var ok = Assert.IsType<ClipOpenResult.Available>(r);
        Assert.Equal("b", ok.Segment.Id);
        Assert.Equal(TimeSpan.FromSeconds(1030), ok.SeekOffset);
    }

    [Fact]
    public void End_instant_belongs_to_next_segment()
    {
        var r = Assert.IsType<ClipOpenResult.Available>(SegmentPicker.Pick([Seg("a", 0, 60), Seg("b", 60, 120)], T0.AddSeconds(60)));
        Assert.Equal("b", r.Segment.Id);
    }

    [Fact]
    public void Last_segment_end_is_no_footage()
    {
        Assert.IsType<ClipOpenResult.NoFootage>(SegmentPicker.Pick([Seg("a", 0, 60)], T0.AddSeconds(60)));
    }

    [Fact]
    public void Gap_before_and_empty_are_no_footage()
    {
        var segs = new[] { Seg("a", 0, 10), Seg("b", 20, 30) };
        Assert.IsType<ClipOpenResult.NoFootage>(SegmentPicker.Pick(segs, T0.AddSeconds(15)));
        Assert.IsType<ClipOpenResult.NoFootage>(SegmentPicker.Pick(segs, T0.AddSeconds(-1)));
        Assert.IsType<ClipOpenResult.NoFootage>(SegmentPicker.Pick([], T0));
    }

    [Fact]
    public void Offset_instant_is_compared_as_utc()
    {
        var ts = new DateTimeOffset(2026, 1, 1, 2, 0, 5, TimeSpan.FromHours(2));
        Assert.IsType<ClipOpenResult.Available>(SegmentPicker.Pick([Seg("a", 0, 10)], ts));
    }

    [Fact]
    public void Overlap_prefers_latest_start()
    {
        var r = Assert.IsType<ClipOpenResult.Available>(SegmentPicker.Pick([Seg("a", 0, 60), Seg("b", 30, 90)], T0.AddSeconds(40)));
        Assert.Equal("b", r.Segment.Id);
    }
}
