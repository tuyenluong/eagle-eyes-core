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
}
