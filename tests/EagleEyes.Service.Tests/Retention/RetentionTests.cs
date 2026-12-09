using EagleEyes.Service.Retention;

namespace EagleEyes.Service.Tests.Retention;

public sealed class RetentionTests
{
    private const string Root = "/rec";
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
    private static readonly RetentionOptions Opts = new() { MaxAgeHours = 24, HighWaterPercent = 90, LowWaterPercent = 80 };

    private static RetentionCandidate Seg(long id, string cam, double hoursAgo, long size = 10, string? path = null) =>
        new(id, cam, path ?? $"{Root}/{cam}/{id}.ts", Now.AddHours(-hoursAgo - 0.01), Now.AddHours(-hoursAgo), size);

    // 100 byte volume: used = 100 - free.
    private static VolumeState Vol(long used) => new(100, 100 - used);

    private static long[] Ids(RetentionPlan p) => p.Deletions.Select(d => d.Segment.Id).ToArray();

    [Fact]
    public void Defaults_are_valid()
    {
        Assert.Empty(RetentionOptionsValidator.Problems(new RetentionOptions()));
        Assert.False(new RetentionOptions().Enabled);
    }

    [Theory]
    [InlineData(0, 90, 80, 60)]
    [InlineData(24, 90, 90, 60)]
    [InlineData(24, 100, 80, 60)]
    [InlineData(24, 90, 0, 60)]
    [InlineData(24, 80, 90, 60)]
    [InlineData(24, 90, 80, 4)]
    public void Invalid_options_are_refused(int hours, int high, int low, int interval)
    {
        var o = new RetentionOptions { MaxAgeHours = hours, HighWaterPercent = high, LowWaterPercent = low, IntervalSeconds = interval };
        Assert.NotEmpty(RetentionOptionsValidator.Problems(o));
        Assert.False(new RetentionOptionsValidator().Validate(null, o).Succeeded);
    }

    [Fact]
    public void Edge_options_are_accepted()
    {
        var o = new RetentionOptions { MaxAgeHours = 1, HighWaterPercent = 99, LowWaterPercent = 1, IntervalSeconds = 5 };
        Assert.Empty(RetentionOptionsValidator.Problems(o));
    }

    [Fact]
    public void Age_only()
    {
        var plan = RetentionPlanner.Plan([Seg(1, "a", 30), Seg(2, "a", 25), Seg(3, "a", 1)], Now, Vol(30), Opts, Root);
        Assert.Equal([1L, 2L], Ids(plan));
        Assert.All(plan.Deletions, d => Assert.Equal(RetentionReason.Age, d.Reason));
        Assert.True(plan.VolumeTargetReached);
    }

    [Fact]
    public void Volume_only_deletes_oldest_first_down_to_low_water()
    {
        var segs = new[] { Seg(1, "a", 5), Seg(2, "a", 4), Seg(3, "a", 3), Seg(4, "a", 2), Seg(5, "a", 1) };
        var plan = RetentionPlanner.Plan(segs, Now, Vol(95), Opts, Root);
        Assert.Equal([1L, 2L], Ids(plan));
        Assert.All(plan.Deletions, d => Assert.Equal(RetentionReason.Volume, d.Reason));
        Assert.True(plan.VolumeTargetReached);
    }

    [Fact]
    public void At_or_below_high_water_deletes_nothing_by_volume()
    {
        var plan = RetentionPlanner.Plan([Seg(1, "a", 5), Seg(2, "a", 1)], Now, Vol(90), Opts, Root);
        Assert.Empty(plan.Deletions);
    }

    [Fact]
    public void Age_pass_alone_suffices_when_it_brings_the_volume_under_high_water()
    {
        var segs = new[] { Seg(1, "a", 30), Seg(2, "a", 5), Seg(3, "a", 4), Seg(4, "a", 1) };
        var plan = RetentionPlanner.Plan(segs, Now, Vol(95), Opts, Root);
        Assert.Equal([1L], Ids(plan));
        Assert.Equal(RetentionReason.Age, plan.Deletions[0].Reason);
    }

    [Fact]
    public void Volume_pass_follows_age_pass_without_listing_a_segment_twice()
    {
        var segs = new[] { Seg(1, "a", 30, size: 5), Seg(2, "a", 5), Seg(3, "a", 4), Seg(4, "a", 1) };
        var plan = RetentionPlanner.Plan(segs, Now, Vol(100), Opts, Root);
        Assert.Equal([1L, 2L, 3L], Ids(plan));
        Assert.Equal([RetentionReason.Age, RetentionReason.Volume, RetentionReason.Volume], plan.Deletions.Select(d => d.Reason));
        Assert.True(plan.VolumeTargetReached);
    }

    [Fact]
    public void Newest_segment_of_each_camera_is_never_deleted()
    {
        var segs = new[] { Seg(1, "a", 40), Seg(2, "b", 40), Seg(3, "b", 50, size: 5) };
        var plan = RetentionPlanner.Plan(segs, Now, Vol(100), Opts, Root);
        Assert.Equal([3L], Ids(plan));
        Assert.False(plan.VolumeTargetReached);
    }

    [Fact]
    public void Paths_outside_the_root_are_never_planned()
    {
        var segs = new[]
        {
            Seg(1, "a", 40, path: "/a/bc/x.ts"),
            Seg(2, "a", 41, path: "/a/b"),
            Seg(3, "a", 42, path: "/clips/a/x.mp4"),
            Seg(4, "a", 43, path: "/A/b/x.ts"),
            Seg(5, "a", 44, path: ""),
            Seg(6, "a", 45), Seg(7, "a", 1),
        };
        var plan = RetentionPlanner.Plan(segs, Now, Vol(100), Opts, "/a/b");
        Assert.Empty(plan.Deletions);

        var plan2 = RetentionPlanner.Plan(segs, Now, Vol(100), Opts, Root);
        Assert.Equal([6L], Ids(plan2));
    }

    [Fact]
    public void Root_with_trailing_separator_still_matches()
    {
        var segs = new[] { Seg(1, "a", 40), Seg(2, "a", 1) };
        Assert.Equal([1L], Ids(RetentionPlanner.Plan(segs, Now, Vol(10), Opts, Root + "/")));
    }

    [Fact]
    public void Target_not_reachable_is_reported()
    {
        var segs = new[] { Seg(1, "a", 5), Seg(2, "a", 1) };
        var plan = RetentionPlanner.Plan(segs, Now, Vol(99), Opts, Root);
        Assert.Equal([1L], Ids(plan));
        Assert.False(plan.VolumeTargetReached);
    }

    [Fact]
    public void Ties_on_start_are_broken_by_id()
    {
        var t = Now.AddHours(-3);
        var segs = new[]
        {
            new RetentionCandidate(9, "a", "/rec/a/9.ts", t, t.AddMinutes(1), 10),
            new RetentionCandidate(3, "a", "/rec/a/3.ts", t, t.AddMinutes(1), 10),
            new RetentionCandidate(5, "a", "/rec/a/5.ts", t, t.AddMinutes(1), 10),
            Seg(10, "a", 1),
        };
        var plan = RetentionPlanner.Plan(segs, Now, Vol(100), Opts, Root);
        Assert.Equal([3L, 5L], Ids(plan));
    }

    [Fact]
    public void Empty_input_plans_nothing()
    {
        var plan = RetentionPlanner.Plan([], Now, Vol(99), Opts, Root);
        Assert.Empty(plan.Deletions);
        Assert.False(plan.VolumeTargetReached);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 101)]
    [InlineData(100, -1)]
    public void Bad_volume_is_an_argument_error(long total, long free) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => RetentionPlanner.Plan([], Now, new VolumeState(total, free), Opts, Root));

    [Fact]
    public void Dot_dot_escape_is_not_under_the_root()
    {
        Assert.False(RetentionPlanner.IsUnder("/rec/../clips/x.mp4", Root));
        var plan = RetentionPlanner.Plan(
            [Seg(1, "a", 50, path: "/rec/../clips/x.mp4"), Seg(2, "a", 49), Seg(3, "a", 1)], Now, Vol(30), Opts, Root);
        Assert.Equal([2L], Ids(plan));
    }

    [Fact]
    public void Dot_dot_that_stays_inside_the_root_is_under()
    {
        Assert.True(RetentionPlanner.IsUnder("/rec/a/../b/x.ts", Root));
        Assert.False(RetentionPlanner.IsUnder("/recx/a.ts", Root));
        Assert.False(RetentionPlanner.IsUnder("/rec", Root));
    }

    [Theory]
    [InlineData("/rec/")]
    [InlineData("/rec//")]
    public void IsUnder_accepts_a_root_with_trailing_separators(string root)
    {
        Assert.True(RetentionPlanner.IsUnder("/rec/a/1.ts", root));
        Assert.False(RetentionPlanner.IsUnder("/recording/1.ts", root));
        Assert.False(RetentionPlanner.IsUnder("/rec/../clips/1.ts", root));
    }
}
