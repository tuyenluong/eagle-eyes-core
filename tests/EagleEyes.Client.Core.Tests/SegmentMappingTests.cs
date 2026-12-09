using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Core.Tests;

public sealed class SegmentMappingTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Maps_to_a_segment_anchored_at_its_start_with_its_length()
    {
        var s = SegmentMapping.ToRecordedSegment("7", T0, T0.AddSeconds(60))!;
        Assert.Equal("7", s.Id);
        Assert.Equal(new TimeRange(T0, T0.AddSeconds(60)), s.Range);
        Assert.Equal(new RecordingAnchor(T0, TimeSpan.Zero, TimeSpan.FromSeconds(60)), s.Anchor);
    }

    [Fact]
    public void A_mapped_segment_feeds_the_picker_with_a_half_open_end()
    {
        var s = SegmentMapping.ToRecordedSegment("7", T0, T0.AddSeconds(60))!;
        var hit = Assert.IsType<ClipOpenResult.Available>(SegmentPicker.Pick([s], T0.AddSeconds(30)));
        Assert.Equal(TimeSpan.FromSeconds(30), hit.SeekOffset);
        Assert.IsType<ClipOpenResult.NoFootage>(SegmentPicker.Pick([s], T0.AddSeconds(60)));
    }

    [Fact]
    public void Offsets_are_normalised_to_utc()
    {
        var s = SegmentMapping.ToRecordedSegment("1", T0.ToOffset(TimeSpan.FromHours(7)), T0.AddMinutes(1).ToOffset(TimeSpan.FromHours(7)))!;
        Assert.Equal(TimeSpan.Zero, s.Range.Start.Offset);
    }

    [Theory]
    [InlineData("", 0, 60)]
    [InlineData(null, 0, 60)]
    [InlineData("1", 60, 60)]
    [InlineData("1", 60, 0)]
    public void An_unusable_segment_maps_to_null(string? id, int startSec, int endSec) =>
        Assert.Null(SegmentMapping.ToRecordedSegment(id, T0.AddSeconds(startSec), T0.AddSeconds(endSec)));
}
