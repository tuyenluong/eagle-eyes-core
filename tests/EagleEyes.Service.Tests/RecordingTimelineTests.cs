using EagleEyes.Service.Recording;

namespace EagleEyes.Service.Tests;

public sealed class RecordingTimelineTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Jitter = TimeSpan.FromMilliseconds(200);

    private static SegmentSpan Seg(double startSeconds, double lengthSeconds) =>
        new(T0.AddSeconds(startSeconds), TimeSpan.FromSeconds(lengthSeconds));

    [Fact]
    public void Back_to_back_segments_leave_no_gap()
    {
        var segments = Enumerable.Range(0, 10).Select(i => Seg(i * 60, 60));
        Assert.Empty(RecordingTimeline.FindGaps(segments, T0, T0 + 10 * Minute, Jitter));
    }

    [Fact]
    public void Wall_clock_jitter_under_the_tolerance_is_not_a_gap()
    {
        var segments = new[] { Seg(0, 60), Seg(60.05, 60), Seg(120.19, 60) };
        Assert.Empty(RecordingTimeline.FindGaps(segments, T0, T0.AddSeconds(180.19), Jitter));
    }

    [Fact]
    public void A_dead_process_shows_up_as_one_gap_with_its_exact_bounds()
    {
        // Process died 30 s into the third segment and came back 7 s later.
        var segments = new[] { Seg(0, 60), Seg(60, 60), Seg(120, 30), Seg(157, 60) };
        var gap = Assert.Single(RecordingTimeline.FindGaps(segments, T0, T0.AddSeconds(217), Jitter));
        Assert.Equal(T0.AddSeconds(150), gap.Start);
        Assert.Equal(T0.AddSeconds(157), gap.End);
        Assert.Equal(TimeSpan.FromSeconds(7), gap.Duration);
    }

    [Fact]
    public void A_lost_keyframe_interval_is_still_reported()
    {
        // 2 s keyframe interval from the clip-cut spike: a missing GOP must not hide under the tolerance.
        var segments = new[] { Seg(0, 60), Seg(62, 60) };
        var gap = Assert.Single(RecordingTimeline.FindGaps(segments, T0, T0.AddSeconds(122), Jitter));
        Assert.Equal(TimeSpan.FromSeconds(2), gap.Duration);
    }

    [Fact]
    public void Nothing_recorded_is_one_gap_over_the_whole_window()
    {
        var gap = Assert.Single(RecordingTimeline.FindGaps([], T0, T0 + Minute, Jitter));
        Assert.Equal(new RecordingGap(T0, T0 + Minute), gap);
    }

    [Fact]
    public void Missing_head_and_tail_of_the_window_are_gaps()
    {
        var gaps = RecordingTimeline.FindGaps([Seg(30, 60)], T0, T0.AddSeconds(120), Jitter);
        Assert.Equal(
            [new RecordingGap(T0, T0.AddSeconds(30)), new RecordingGap(T0.AddSeconds(90), T0.AddSeconds(120))],
            gaps);
    }

    [Fact]
    public void Order_and_overlap_do_not_create_or_hide_gaps()
    {
        // Out of order, one segment inside another, one straddling the window start: a restart that
        // briefly ran two writers must not read as a gap, and the hole at 200 s must still show.
        var segments = new[] { Seg(120, 60), Seg(-10, 70), Seg(60, 60), Seg(70, 10), Seg(210, 30) };
        var gap = Assert.Single(RecordingTimeline.FindGaps(segments, T0, T0.AddSeconds(240), Jitter));
        Assert.Equal(new RecordingGap(T0.AddSeconds(180), T0.AddSeconds(210)), gap);
    }

    [Fact]
    public void Segments_outside_the_window_are_ignored()
    {
        var segments = new[] { Seg(-120, 60), Seg(0, 60), Seg(500, 60) };
        Assert.Empty(RecordingTimeline.FindGaps(segments, T0, T0 + Minute, Jitter));
    }

    [Fact]
    public void Bad_input_is_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingTimeline.FindGaps([], T0 + Minute, T0, Jitter));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingTimeline.FindGaps([], T0, T0, TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentException>(() => RecordingTimeline.FindGaps([Seg(0, -1)], T0, T0 + Minute, Jitter));
    }
}

public sealed class RestartBackoffTests
{
    private static readonly TimeSpan Crash = TimeSpan.FromSeconds(3);

    [Fact]
    public void Delay_doubles_on_each_failure_in_a_row_and_stops_at_the_cap()
    {
        var backoff = RestartBackoff.CreateDefault();
        var delays = Enumerable.Range(0, 9).Select(_ => backoff.NextDelay(Crash).TotalSeconds).ToArray();
        Assert.Equal([1, 2, 4, 8, 16, 32, 60, 60, 60], delays);
        Assert.Equal(9, backoff.ConsecutiveFailures);
    }

    [Fact]
    public void A_healthy_run_resets_the_streak()
    {
        var backoff = RestartBackoff.CreateDefault();
        for (var i = 0; i < 6; i++) backoff.NextDelay(Crash);
        Assert.Equal(TimeSpan.FromSeconds(1), backoff.NextDelay(TimeSpan.FromHours(5)));
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.NextDelay(Crash));
    }

    [Fact]
    public void A_run_just_short_of_stable_does_not_reset()
    {
        var backoff = RestartBackoff.CreateDefault();
        backoff.NextDelay(Crash);
        Assert.Equal(TimeSpan.FromSeconds(2), backoff.NextDelay(backoff.StableAfter - TimeSpan.FromTicks(1)));
    }

    [Fact]
    public void A_very_long_streak_does_not_overflow()
    {
        var backoff = new RestartBackoff(TimeSpan.FromSeconds(1), TimeSpan.MaxValue, TimeSpan.FromMinutes(2));
        var last = TimeSpan.Zero;
        for (var i = 0; i < 200; i++) last = backoff.NextDelay(Crash);
        Assert.True(last > TimeSpan.Zero);
    }

    [Fact]
    public void Bad_settings_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RestartBackoff(TimeSpan.Zero, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RestartBackoff(TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RestartBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1), TimeSpan.Zero));
    }
}
