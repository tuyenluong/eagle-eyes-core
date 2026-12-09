using EagleEyes.Service.Clips;

namespace EagleEyes.Service.Tests.Clips;

public sealed class ClipPlannerTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);
    private static ClipSegment Seg(string name, int startSec, int endSec) => new(name, T0.AddSeconds(startSec), T0.AddSeconds(endSec));
    private static readonly TimeSpan S5 = TimeSpan.FromSeconds(5);

    [Fact]
    public void Window_inside_one_segment_gives_one_entry_with_offsets()
    {
        var r = ClipPlanner.Plan([Seg("a", 0, 60), Seg("b", 60, 120)], T0.AddSeconds(30), S5, S5, _ => true);
        var e = Assert.Single(r.Entries!);
        Assert.Equal("a", e.Path);
        Assert.Equal(TimeSpan.FromSeconds(25), e.In);
        Assert.Equal(TimeSpan.FromSeconds(35), e.Out);
        Assert.False(e.ToEnd);
    }

    [Fact]
    public void Window_spanning_two_segments_gives_two_entries()
    {
        var r = ClipPlanner.Plan([Seg("b", 60, 120), Seg("a", 0, 60)], T0.AddSeconds(60), S5, S5, _ => true);
        Assert.Equal(["a", "b"], r.Entries!.Select(e => e.Path));
        Assert.Equal(TimeSpan.FromSeconds(55), r.Entries![0].In);
        Assert.True(r.Entries![0].ToEnd);
        Assert.Equal(TimeSpan.Zero, r.Entries![1].In);
        Assert.Equal(S5, r.Entries![1].Out);
    }

    [Fact]
    public void Window_before_the_first_row_is_no_footage()
    {
        var r = ClipPlanner.Plan([Seg("a", 100, 160)], T0.AddSeconds(30), S5, S5, _ => true);
        Assert.Equal(ClipUnavailableReason.NoFootage, r.Reason);
    }

    [Fact]
    public void Window_running_past_the_last_row_is_partial()
    {
        var r = ClipPlanner.Plan([Seg("a", 0, 60)], T0.AddSeconds(58), S5, S5, _ => true);
        Assert.Equal(ClipUnavailableReason.PartialFootage, r.Reason);
    }

    [Fact]
    public void Window_starting_before_the_first_row_but_overlapping_it_is_partial()
    {
        var r = ClipPlanner.Plan([Seg("a", 0, 60)], T0.AddSeconds(2), S5, S5, _ => true);
        Assert.Equal(ClipUnavailableReason.PartialFootage, r.Reason);
    }

    [Fact]
    public void Hole_between_rows_is_partial()
    {
        var r = ClipPlanner.Plan([Seg("a", 0, 60), Seg("b", 70, 130)], T0.AddSeconds(62), TimeSpan.FromSeconds(10), S5, _ => true);
        Assert.Equal(ClipUnavailableReason.PartialFootage, r.Reason);
    }

    [Fact]
    public void Missing_file_is_reported()
    {
        var r = ClipPlanner.Plan([Seg("a", 0, 60), Seg("b", 60, 120)], T0.AddSeconds(60), S5, S5, p => p != "b");
        Assert.Equal(ClipUnavailableReason.FileMissing, r.Reason);
    }

    [Fact]
    public void Open_segment_is_ignored()
    {
        var r = ClipPlanner.Plan([new ClipSegment("a", T0, null)], T0.AddSeconds(30), S5, S5, _ => true);
        Assert.Equal(ClipUnavailableReason.NoFootage, r.Reason);
    }
}
