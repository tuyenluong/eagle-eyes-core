using EagleEyes.Service.Recording;

namespace EagleEyes.Service.Tests;

public sealed class SegmentCloseDetectorTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
    private const SegmentContainer Ts = SegmentContainer.MpegTs;

    [Fact]
    public void A_good_name_gives_its_utc_start()
    {
        Assert.True(SegmentCloseDetector.TryParseStart("/rec/cam-1/20261208T040000Z.ts", Ts, out var start));
        Assert.Equal(T0, start);
        Assert.Equal(TimeSpan.Zero, start.Offset);
    }

    [Theory]
    [InlineData("20261208T040000Z.mp4")]
    [InlineData("20261208T040000.ts")]
    [InlineData("20261308T040000Z.ts")]
    [InlineData("segments.csv")]
    [InlineData("x20261208T040000Z.ts")]
    [InlineData("")]
    public void A_bad_name_is_ignored(string name)
    {
        Assert.False(SegmentCloseDetector.TryParseStart(name, Ts, out _));
        Assert.Empty(SegmentCloseDetector.Detect([name], Ts, T0.AddHours(1)));
    }

    [Fact]
    public void The_newest_file_is_open_and_older_files_close_at_their_successors_start()
    {
        var closed = SegmentCloseDetector.Detect(
            ["c/20261208T040200Z.ts", "c/20261208T040000Z.ts", "c/20261208T040100Z.ts", "c/notes.txt"], Ts);

        Assert.Equal(2, closed.Count);
        Assert.Equal("c/20261208T040000Z.ts", closed[0].Path);
        Assert.Equal(TimeSpan.FromSeconds(60), closed[0].Duration);
        Assert.Equal(T0.AddMinutes(2), closed[1].EndedAt);
    }

    [Fact]
    public void A_single_file_is_open_until_the_process_exits()
    {
        Assert.Empty(SegmentCloseDetector.Detect(["20261208T040000Z.ts"], Ts));
    }

    [Fact]
    public void On_exit_the_newest_file_closes_at_the_exit_instant()
    {
        var closed = SegmentCloseDetector.Detect(
            ["20261208T040000Z.ts", "20261208T040100Z.ts"], Ts, T0.AddSeconds(95));

        Assert.Equal(2, closed.Count);
        Assert.Equal(TimeSpan.FromSeconds(35), closed[1].Duration);
    }

    [Fact]
    public void A_newest_file_that_would_end_before_it_starts_is_left_out()
    {
        Assert.Empty(SegmentCloseDetector.Detect(["20261208T040000Z.ts"], Ts, T0));
    }

    private static Func<string, DateTimeOffset?> Created(params (string Path, DateTimeOffset? At)[] times) =>
        path => times.FirstOrDefault(t => t.Path == path).At;

    [Fact]
    public void A_creation_time_inside_the_window_is_the_start()
    {
        var created = T0.AddMilliseconds(730);
        Assert.Equal(created, SegmentCloseDetector.RefineStart(T0, created));
        Assert.Equal(T0.AddMilliseconds(-50), SegmentCloseDetector.RefineStart(T0, T0.AddMilliseconds(-50)));
        Assert.Equal(T0.AddMilliseconds(1049), SegmentCloseDetector.RefineStart(T0, T0.AddMilliseconds(1049)));
    }

    [Theory]
    [InlineData(-51)]
    [InlineData(-5000)]
    [InlineData(1050)]
    [InlineData(1500)]
    [InlineData(60_000)]
    public void A_creation_time_outside_the_window_falls_back_to_the_stamp(int offsetMs)
    {
        Assert.Equal(T0, SegmentCloseDetector.RefineStart(T0, T0.AddMilliseconds(offsetMs)));
    }

    [Fact]
    public void An_unknown_creation_time_falls_back_to_the_stamp()
    {
        Assert.Equal(T0, SegmentCloseDetector.RefineStart(T0, null));

        var closed = SegmentCloseDetector.Detect(
            ["20261208T040000Z.ts", "20261208T040002Z.ts", "20261208T040004Z.ts"], Ts, null, _ => null);
        Assert.Equal(T0, closed[0].StartedAt);
        Assert.Equal(TimeSpan.FromSeconds(2), closed[0].Duration);
    }

    [Fact]
    public void A_segment_ends_at_the_refined_start_of_the_next()
    {
        var closed = SegmentCloseDetector.Detect(
            ["20261208T040000Z.ts", "20261208T040002Z.ts", "20261208T040004Z.ts"], Ts, T0.AddSeconds(5),
            Created(
                ("20261208T040000Z.ts", T0.AddMilliseconds(900)),
                ("20261208T040002Z.ts", T0.AddMilliseconds(2950)),
                ("20261208T040004Z.ts", T0.AddMilliseconds(4100))));

        Assert.Equal(3, closed.Count);
        Assert.Equal(T0.AddMilliseconds(900), closed[0].StartedAt);
        Assert.Equal(T0.AddMilliseconds(2950), closed[0].EndedAt);
        Assert.Equal(TimeSpan.FromMilliseconds(2050), closed[0].Duration);
        Assert.Equal(closed[0].EndedAt, closed[1].StartedAt);
        Assert.Equal(T0.AddMilliseconds(4100), closed[1].EndedAt);
        Assert.Equal(closed[1].EndedAt, closed[2].StartedAt);
        Assert.Equal(T0.AddSeconds(5), closed[2].EndedAt);
    }

    [Fact]
    public void A_refinement_that_would_invert_a_segment_falls_back_to_the_stamps()
    {
        // 04:00:00 created at +1.04 s and 04:00:01 created at +0.98 s: both inside their windows,
        // but taken together the first segment would end before it starts.
        var closed = SegmentCloseDetector.Detect(
            ["20261208T040000Z.ts", "20261208T040001Z.ts"], Ts, null,
            Created(
                ("20261208T040000Z.ts", T0.AddMilliseconds(1040)),
                ("20261208T040001Z.ts", T0.AddMilliseconds(980))));

        var segment = Assert.Single(closed);
        Assert.Equal(T0, segment.StartedAt);
        Assert.Equal(T0.AddSeconds(1), segment.EndedAt);
    }

    [Fact]
    public void A_refined_final_start_after_the_exit_falls_back_to_the_stamp()
    {
        var closed = SegmentCloseDetector.Detect(
            ["20261208T040000Z.ts"], Ts, T0.AddMilliseconds(500),
            Created(("20261208T040000Z.ts", T0.AddMilliseconds(800))));

        var segment = Assert.Single(closed);
        Assert.Equal(T0, segment.StartedAt);
        Assert.Equal(T0.AddMilliseconds(500), segment.EndedAt);
    }
}
