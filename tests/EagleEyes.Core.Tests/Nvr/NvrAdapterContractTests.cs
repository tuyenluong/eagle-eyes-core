using EagleEyes.Core.Nvr;

namespace EagleEyes.Core.Tests.Nvr;

public class NvrAdapterContractTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 10, 0, 0, TimeSpan.Zero);

    private static NvrTimeRange Range(int fromMin, int toMin) => new(T0.AddMinutes(fromMin), T0.AddMinutes(toMin));

    private static FakeNvrAdapter Nvr() => new FakeNvrAdapter()
        .AddChannel("1", "Door")
        .AddChannel("2", "Yard", online: false)
        .AddRecording("1", T0, T0.AddMinutes(10))
        .AddRecording("1", T0.AddMinutes(20), T0.AddMinutes(30));

    [Fact]
    public async Task ListChannels_ReturnsAllIncludingOffline()
    {
        var channels = await Nvr().ListChannelsAsync(CancellationToken.None);

        Assert.Equal(["1", "2"], channels.Select(c => c.Id.Value));
        Assert.False(channels[1].Online);
    }

    [Fact]
    public async Task GetLiveUri_ReturnsRtspUri()
    {
        var uri = await Nvr().GetLiveUriAsync(new NvrChannelId("1"), CancellationToken.None);

        Assert.Equal("rtsp", uri.Scheme);
    }

    [Fact]
    public async Task FindRecordings_ReturnsOnlyOverlappingOldestFirst()
    {
        var found = await Nvr().FindRecordingsAsync(new NvrChannelId("1"), Range(5, 25), CancellationToken.None);

        Assert.Equal(2, found.Count);
        Assert.True(found[0].Range.From < found[1].Range.From);
    }

    [Fact]
    public async Task FindRecordings_TouchingEdgeIsNotOverlap()
    {
        var found = await Nvr().FindRecordingsAsync(new NvrChannelId("1"), Range(10, 20), CancellationToken.None);

        Assert.Empty(found);
    }

    [Fact]
    public async Task FindRecordings_OtherChannelHasNone()
    {
        var found = await Nvr().FindRecordingsAsync(new NvrChannelId("2"), Range(0, 60), CancellationToken.None);

        Assert.Empty(found);
    }

    [Fact]
    public async Task FetchWindow_ClampsToWhatWasRecorded()
    {
        var window = await Nvr().FetchWindowAsync(new NvrChannelId("1"), Range(-5, 5), CancellationToken.None);

        Assert.Equal(T0, window.Range.From);
        Assert.Equal(T0.AddMinutes(5), window.Range.To);
        Assert.EndsWith(".mp4", window.Path);
    }

    [Fact]
    public async Task FetchWindow_NothingRecorded_Throws()
    {
        await Assert.ThrowsAsync<NvrWindowUnavailableException>(
            () => Nvr().FetchWindowAsync(new NvrChannelId("1"), Range(12, 18), CancellationToken.None));
    }

    [Fact]
    public async Task UnknownChannel_ThrowsOnEveryChannelCall()
    {
        var nvr = Nvr();
        var unknown = new NvrChannelId("99");

        await Assert.ThrowsAsync<NvrChannelNotFoundException>(() => nvr.GetLiveUriAsync(unknown, CancellationToken.None));
        await Assert.ThrowsAsync<NvrChannelNotFoundException>(() => nvr.FindRecordingsAsync(unknown, Range(0, 1), CancellationToken.None));
        await Assert.ThrowsAsync<NvrChannelNotFoundException>(() => nvr.FetchWindowAsync(unknown, Range(0, 1), CancellationToken.None));
    }

    [Fact]
    public async Task CancelledToken_Throws()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var nvr = Nvr();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nvr.ListChannelsAsync(cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nvr.FetchWindowAsync(new NvrChannelId("1"), Range(0, 5), cts.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nvr.GetHealthAsync(cts.Token));
    }

    [Fact]
    public async Task Health_ReportsDisksChannelsAndClockOffset()
    {
        var nvr = Nvr();
        nvr.Disks.Add(new NvrDisk("hdd1", true, 4_000, 1_000));
        nvr.ClockOffset = TimeSpan.FromSeconds(3);

        var health = await nvr.GetHealthAsync(CancellationToken.None);

        Assert.Single(health.Disks);
        Assert.Equal(1, health.ChannelsOnline);
        Assert.Equal(2, health.ChannelsTotal);
        Assert.Equal(TimeSpan.FromSeconds(3), health.ClockOffset);
    }

    [Fact]
    public void Fake_DeclaresCurrentSeamVersion()
    {
        Assert.Equal(new SeamVersion(INvrAdapter.CurrentVersion), Nvr().Version);
    }

    [Fact]
    public void Range_EndNotAfterStart_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new NvrTimeRange(T0, T0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NvrTimeRange(T0, T0.AddSeconds(-1)));
    }

    [Fact]
    public void Range_NonUtc_Throws()
    {
        var local = new DateTimeOffset(2026, 1, 1, 10, 0, 0, TimeSpan.FromHours(7));

        Assert.Throws<ArgumentException>(() => new NvrTimeRange(local, T0.AddDays(1)));
        Assert.Throws<ArgumentException>(() => new NvrTimeRange(T0, local.AddDays(1)));
    }

    [Fact]
    public void ChannelId_Blank_Throws()
    {
        Assert.Throws<ArgumentException>(() => new NvrChannelId(" "));
    }
}
