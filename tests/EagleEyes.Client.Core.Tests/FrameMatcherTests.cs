using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Core.Tests;

public class FrameMatcherTests
{
    // 25 fps on a 90 kHz clock: one frame every 3600 units (40 ms).
    private static readonly long[] Frames = [90_000, 93_600, 97_200, 100_800, 104_400];
    private static readonly Timebase Tb = Timebase.Rtp90kHz;

    private static TimeSpan Ms(double ms) => TimeSpan.FromTicks((long)Math.Round(ms * TimeSpan.TicksPerMillisecond));

    [Fact]
    public void Exact_pts_matches_that_frame()
    {
        var match = FrameMatcher.Match(Frames, Tb, Ms(1040)); // 93_600 / 90_000 s
        Assert.Equal(new FrameMatch(1, 93_600, IsExact: true), match);
    }

    [Fact]
    public void Pts_between_frames_matches_the_nearest()
    {
        Assert.Equal(new FrameMatch(1, 93_600, false), FrameMatcher.Match(Frames, Tb, Ms(1050)));
        Assert.Equal(new FrameMatch(2, 97_200, false), FrameMatcher.Match(Frames, Tb, Ms(1070)));
    }

    [Fact]
    public void Exactly_halfway_goes_to_the_earlier_frame()
    {
        Assert.Equal(new FrameMatch(1, 93_600, false), FrameMatcher.Match(Frames, Tb, Ms(1060)));
    }

    [Fact]
    public void Gap_wider_than_a_frame_leaves_the_middle_unmatched()
    {
        // 97_200 was dropped; the median interval is still 3600.
        long[] withDrop = [90_000, 93_600, 100_800, 104_400];
        Assert.Null(FrameMatcher.Match(withDrop, Tb, Ms(1080))); // 97_200, 3600 from both neighbours
        Assert.Equal(new FrameMatch(1, 93_600, false), FrameMatcher.Match(withDrop, Tb, Ms(1060)));
    }

    [Fact]
    public void Before_the_first_frame_matches_only_within_half_an_interval()
    {
        Assert.Equal(new FrameMatch(0, 90_000, false), FrameMatcher.Match(Frames, Tb, Ms(980)));
        Assert.Null(FrameMatcher.Match(Frames, Tb, Ms(979)));
        Assert.Null(FrameMatcher.Match(Frames, Tb, TimeSpan.Zero));
    }

    [Fact]
    public void After_the_last_frame_matches_only_within_half_an_interval()
    {
        Assert.Equal(new FrameMatch(4, 104_400, false), FrameMatcher.Match(Frames, Tb, Ms(1180)));
        Assert.Null(FrameMatcher.Match(Frames, Tb, Ms(1181)));
        Assert.Null(FrameMatcher.Match(Frames, Tb, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Explicit_interval_overrides_the_estimate()
    {
        Assert.Null(FrameMatcher.Match(Frames, Tb, Ms(1050), frameInterval: 1000));
    }

    [Fact]
    public void Empty_list_matches_nothing()
    {
        Assert.Null(FrameMatcher.Match([], Tb, Ms(1000)));
    }

    [Fact]
    public void Single_frame_without_interval_matches_only_exactly()
    {
        long[] one = [90_000];
        Assert.Equal(new FrameMatch(0, 90_000, true), FrameMatcher.Match(one, Tb, Ms(1000)));
        Assert.Null(FrameMatcher.Match(one, Tb, Ms(1001)));
    }

    [Fact]
    public void Millisecond_timebase_works_too()
    {
        long[] frames = [0, 33, 67, 100];
        var match = FrameMatcher.Match(frames, new Timebase(1, 1000), Ms(70));
        Assert.Equal(new FrameMatch(2, 67, false), match);
    }

    [Fact]
    public void Pts_beyond_33_bits_is_matched_without_wraparound()
    {
        // The contract's pts is a protobuf Duration (int64 seconds), so it never wraps the way a raw
        // 33-bit MPEG-TS PTS does; a value past 2^33 at 90 kHz is just a larger offset.
        const long start = (1L << 33) + 1_000;
        long[] frames = [start, start + 3600, start + 7200];
        var eventPts = Tb.ToTimeSpan(start + 3600);

        Assert.Equal(new FrameMatch(1, start + 3600, true), FrameMatcher.Match(frames, Tb, eventPts));
    }

    [Fact]
    public void Timebase_conversion_round_trips_at_90kHz()
    {
        foreach (var pts in new long[] { 0, 1, 3600, 90_000, 123_456_789 })
        {
            Assert.Equal(pts, Tb.FromTimeSpan(Tb.ToTimeSpan(pts)));
        }
    }

    [Fact]
    public void Median_interval_ignores_a_single_dropped_frame()
    {
        Assert.Equal(3600, FrameMatcher.EstimateInterval([0, 3600, 7200, 14_400, 18_000]));
    }
}

public class SeekMapperTests
{
    private static readonly DateTimeOffset SegmentStart = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Ts_utc_maps_to_anchor_pts_plus_offset()
    {
        var anchor = new RecordingAnchor(SegmentStart, TimeSpan.FromSeconds(12.5));
        var seek = SeekMapper.ToSeekPosition(SegmentStart.AddTicks(300_400_000), anchor);
        Assert.Equal(TimeSpan.FromTicks(425_400_000), seek);
    }

    [Fact]
    public void Same_instant_written_with_another_offset_seeks_to_the_same_place()
    {
        var anchor = new RecordingAnchor(SegmentStart, TimeSpan.Zero);
        var utc = SegmentStart.AddMinutes(5);
        var plusSeven = utc.ToOffset(TimeSpan.FromHours(7));

        Assert.Equal(SeekMapper.ToSeekPosition(utc, anchor), SeekMapper.ToSeekPosition(plusSeven, anchor));
        Assert.Equal(TimeSpan.FromMinutes(5), SeekMapper.ToSeekPosition(plusSeven, anchor));
    }

    [Fact]
    public void Before_the_anchor_is_outside_the_recording()
    {
        var anchor = new RecordingAnchor(SegmentStart, TimeSpan.Zero);
        Assert.Null(SeekMapper.ToSeekPosition(SegmentStart.AddMilliseconds(-1), anchor));
    }

    [Fact]
    public void Past_the_known_duration_is_outside_the_recording()
    {
        var anchor = new RecordingAnchor(SegmentStart, TimeSpan.Zero, TimeSpan.FromMinutes(10));
        Assert.Equal(TimeSpan.FromMinutes(10), SeekMapper.ToSeekPosition(SegmentStart.AddMinutes(10), anchor));
        Assert.Null(SeekMapper.ToSeekPosition(SegmentStart.AddMinutes(10).AddTicks(1), anchor));
    }
}
