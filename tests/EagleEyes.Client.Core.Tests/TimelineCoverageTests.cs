using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Core.Tests;

public class TimelineCoverageTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Jitter = TimeSpan.FromMilliseconds(100);

    private static DateTimeOffset At(double seconds) => T0.AddTicks((long)(seconds * TimeSpan.TicksPerSecond));

    private static TimeRange R(double from, double to) => new(At(from), At(to));

    [Fact]
    public void Unsorted_overlapping_and_adjacent_segments_merge()
    {
        var merged = TimelineCoverage.Merge([R(50, 60), R(0, 10), R(5, 20), R(20, 30), R(55, 58)], Jitter);
        Assert.Equal([R(0, 30), R(50, 60)], merged);
    }

    [Fact]
    public void Jitter_within_tolerance_is_not_a_gap()
    {
        var merged = TimelineCoverage.Merge([R(0, 10), R(10.08, 20)], Jitter);
        Assert.Equal([R(0, 20)], merged);
    }

    [Fact]
    public void Separation_beyond_tolerance_stays_split()
    {
        var merged = TimelineCoverage.Merge([R(0, 10), R(10.2, 20)], Jitter);
        Assert.Equal([R(0, 10), R(10.2, 20)], merged);
    }

    [Fact]
    public void Contained_segment_does_not_shrink_the_range()
    {
        Assert.Equal([R(0, 100)], TimelineCoverage.Merge([R(0, 100), R(10, 20)], Jitter));
    }

    [Fact]
    public void Empty_and_inverted_segments_are_ignored()
    {
        Assert.Equal([R(0, 10)], TimelineCoverage.Merge([R(5, 5), R(30, 20), R(0, 10)], Jitter));
    }

    [Fact]
    public void Segments_given_with_offsets_merge_on_the_instant()
    {
        var plusSeven = new TimeRange(At(10).ToOffset(TimeSpan.FromHours(7)), At(20).ToOffset(TimeSpan.FromHours(7)));
        var merged = TimelineCoverage.Merge([R(0, 10), plusSeven], TimeSpan.Zero);

        Assert.Single(merged);
        Assert.Equal(At(0), merged[0].Start);
        Assert.Equal(At(20), merged[0].End);
        Assert.Equal(TimeSpan.Zero, merged[0].Start.Offset);
    }

    [Fact]
    public void Duration_form_builds_the_same_range()
    {
        Assert.Equal(R(10, 70), TimeRange.FromDuration(At(10), TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public void Gaps_inside_a_window_include_both_edges()
    {
        var gaps = TimelineCoverage.Gaps([R(10, 20), R(40, 50)], R(0, 60), Jitter);
        Assert.Equal([R(0, 10), R(20, 40), R(50, 60)], gaps);
    }

    [Fact]
    public void Segments_crossing_the_window_are_clipped()
    {
        var gaps = TimelineCoverage.Gaps([R(-100, 20), R(40, 500)], R(0, 60), Jitter);
        Assert.Equal([R(20, 40)], gaps);
    }

    [Fact]
    public void Fully_covered_window_has_no_gaps()
    {
        Assert.Empty(TimelineCoverage.Gaps([R(0, 30), R(30.05, 60)], R(0, 60), Jitter));
    }

    [Fact]
    public void No_segments_means_the_whole_window_is_a_gap()
    {
        Assert.Equal([R(0, 60)], TimelineCoverage.Gaps([], R(0, 60), Jitter));
    }

    [Fact]
    public void Segments_outside_the_window_do_not_count()
    {
        Assert.Equal([R(0, 60)], TimelineCoverage.Gaps([R(-50, -10), R(70, 80)], R(0, 60), Jitter));
    }

    [Fact]
    public void Jitter_at_the_window_edge_is_not_a_gap()
    {
        Assert.Empty(TimelineCoverage.Gaps([R(0.05, 59.95)], R(0, 60), Jitter));
    }

    [Fact]
    public void Empty_window_has_no_gaps()
    {
        Assert.Empty(TimelineCoverage.Gaps([R(0, 10)], R(5, 5), Jitter));
    }

    [Fact]
    public void Negative_tolerance_is_rejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TimelineCoverage.Merge([R(0, 1)], TimeSpan.FromTicks(-1)));
    }
}
