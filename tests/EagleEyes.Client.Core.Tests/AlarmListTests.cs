using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Core.Tests;

public class AlarmListTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private static AlarmEntry E(ulong cursor, int sec, string cam = "c1", string cls = "person") =>
        new(cursor, cam, cls, T0.AddSeconds(sec), new NormalizedBox(0, 0, 1, 1), TimeSpan.Zero);

    [Fact]
    public void Newest_first_with_cursor_descending_tiebreak()
    {
        var l = new AlarmList();
        l.AddRange([E(1, 1), E(3, 5), E(2, 5), E(4, 3)]);
        Assert.Equal(new ulong[] { 3, 2, 4, 1 }, l.Entries.Select(e => e.Cursor));
    }

    [Fact]
    public void Cursor_tiebreak_is_numeric_not_text()
    {
        var l = new AlarmList();
        l.AddRange([E(9, 5), E(10, 5), E(100, 5)]);
        Assert.Equal(new ulong[] { 100, 10, 9 }, l.Entries.Select(e => e.Cursor));
    }

    [Fact]
    public void Replay_does_not_double_entries()
    {
        var l = new AlarmList();
        Assert.True(l.Add(E(1, 1)));
        Assert.False(l.Add(E(1, 1)));
        Assert.Equal(1, l.AddRange([E(1, 1), E(2, 2)]));
        Assert.Equal(2, l.Count);
    }

    [Fact]
    public void Offsets_compare_by_instant()
    {
        var l = new AlarmList();
        l.Add(E(1, 0) with { TsUtc = new DateTimeOffset(2026, 1, 1, 2, 0, 0, TimeSpan.FromHours(2)) });
        l.Add(E(2, 1));
        Assert.Equal(new ulong[] { 2, 1 }, l.Entries.Select(e => e.Cursor));
    }

    [Fact]
    public void Filters_by_camera_and_class_and_empty_means_all()
    {
        var l = new AlarmList();
        l.AddRange([E(1, 1, "c1", "person"), E(2, 2, "c2", "person"), E(3, 3, "c1", "car")]);
        Assert.Equal(3, l.Filter().Count);
        Assert.Equal(3, l.Filter(new HashSet<string>(), new HashSet<string>()).Count);
        Assert.Equal(new ulong[] { 3, 1 }, l.Filter(new HashSet<string> { "c1" }).Select(e => e.Cursor));
        Assert.Equal(new ulong[] { 1 }, l.Filter(new HashSet<string> { "c1" }, new HashSet<string> { "person" }).Select(e => e.Cursor));
    }

    [Fact]
    public void Cap_drops_oldest_and_allows_its_cursor_back_only_if_newer()
    {
        var l = new AlarmList(2);
        l.AddRange([E(1, 1), E(2, 2), E(3, 3)]);
        Assert.Equal(new ulong[] { 3, 2 }, l.Entries.Select(e => e.Cursor));
        Assert.False(l.Add(E(50, 0)));
        Assert.True(l.Add(E(1, 10)));
        Assert.Equal(new ulong[] { 1, 3 }, l.Entries.Select(e => e.Cursor));
    }

    [Fact]
    public void Cap_must_be_positive() => Assert.Throws<ArgumentOutOfRangeException>(() => new AlarmList(0));
}
