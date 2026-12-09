using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

public sealed class CameraWallPresenterTests : IDisposable
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private readonly ManualTimeProvider _time = new();
    private readonly FakeDecoderFactory _factory = new();
    private readonly CameraWallPresenter _presenter;
    private int _changes;

    public CameraWallPresenterTests()
    {
        _presenter = new CameraWallPresenter(_factory, _time, Timings, layout: 4);
        _presenter.SetCameras(Enumerable.Range(1, 6).Select(i => new WallCamera($"cam-{i}", $"Camera {i}")).ToArray());
        _presenter.Changed += (_, _) => _changes++;
    }

    public void Dispose() => _presenter.Dispose();

    [Fact]
    public void SlotsFollowTileStates()
    {
        Assert.Equal(4, _presenter.Slots.Count);
        Assert.All(_presenter.Slots, s => Assert.Equal(TileState.Connecting, s.State));
        Assert.Equal("Camera 1", _presenter.Slots[0].Label);

        _factory.ForSlot(0).EmitFrame();
        _presenter.Tick();

        Assert.Equal(TileState.Playing, _presenter.Slots[0].State);
        Assert.Equal("Playing", _presenter.Slots[0].StateText);
        Assert.Equal(TileState.Connecting, _presenter.Slots[1].State);
    }

    [Fact]
    public void LayoutSwitchAndPagingUpdateSlots()
    {
        _presenter.NextPage();
        Assert.Equal(1, _presenter.PageIndex);
        Assert.Equal(2, _presenter.PageCount);
        Assert.Equal("cam-5", _presenter.Slots[0].CameraId);
        Assert.Equal("cam-6", _presenter.Slots[1].CameraId);
        Assert.Null(_presenter.Slots[2].CameraId);
        Assert.Equal(TileState.Idle, _presenter.Slots[2].State);

        _presenter.PreviousPage();
        Assert.Equal("cam-1", _presenter.Slots[0].CameraId);

        _presenter.SetLayout(9);
        Assert.Equal(9, _presenter.Slots.Count);
        Assert.Equal(1, _presenter.PageCount);
        Assert.Equal("cam-6", _presenter.Slots[5].CameraId);

        _presenter.SetLayout(1);
        Assert.Single(_presenter.Slots);
        Assert.Equal(6, _presenter.PageCount);
    }

    [Fact]
    public void FailedTileShowsFailedOthersKeepOwnState()
    {
        _factory.ForSlot(0).EmitFrame();
        _factory.ForSlot(1).EmitError("boom");
        _presenter.Tick();

        Assert.Equal(TileState.Playing, _presenter.Slots[0].State);
        Assert.Equal(TileState.Failed, _presenter.Slots[1].State);
        Assert.Equal("Failed", _presenter.Slots[1].StateText);
        Assert.Equal(TileState.Connecting, _presenter.Slots[2].State);
    }

    [Fact]
    public void TickRaisesChangedOnlyOnChange()
    {
        _presenter.Tick();
        Assert.Equal(0, _changes);

        _factory.ForSlot(0).EmitFrame();
        _presenter.Tick();
        Assert.Equal(1, _changes);

        _presenter.Tick();
        Assert.Equal(1, _changes);

        _time.Advance(TimeSpan.FromSeconds(4)); // slot 0 stalls, others hit nothing yet
        _presenter.Tick();
        Assert.Equal(2, _changes);
        Assert.Equal(TileState.Stalled, _presenter.Slots[0].State);
    }

    [Fact]
    public void FullscreenShowsOneSlotAndExitRestoresPage()
    {
        _presenter.NextPage();
        _changes = 0;

        _presenter.EnterFullscreen(1);
        Assert.Equal(1, _presenter.FullscreenSlot);
        var only = Assert.Single(_presenter.Slots);
        Assert.Equal("cam-6", only.CameraId);
        Assert.Equal(1, _changes);

        _presenter.ExitFullscreen();
        Assert.Null(_presenter.FullscreenSlot);
        Assert.Equal(4, _presenter.Slots.Count);
        Assert.Equal("cam-5", _presenter.Slots[0].CameraId);
        Assert.Equal(1, _presenter.PageIndex);
        Assert.Equal(2, _changes);
    }

    [Fact]
    public void ToggleEntersFullscreenOnMainStreamAndReleasesOthers()
    {
        _presenter.ToggleFullscreen(2);

        Assert.True(_presenter.IsFullscreen);
        Assert.Equal(2, _presenter.FullscreenSlot);
        Assert.Equal("cam-3", Assert.Single(_presenter.Slots).CameraId);
        Assert.Equal(StreamKind.Main, _factory.ForSlot(2).Stream);
        Assert.Equal(1, _factory.OpenCount);
        Assert.True(_factory.ForSlot(2).IsOpen);
    }

    [Fact]
    public void ToggleWhileFullscreenExitsAndReturnsToSubStreams()
    {
        _presenter.ToggleFullscreen(2);
        _presenter.ToggleFullscreen(0);

        Assert.False(_presenter.IsFullscreen);
        Assert.Equal(4, _presenter.Slots.Count);
        Assert.Equal(4, _factory.OpenCount);
        Assert.All(Enumerable.Range(0, 4), i => Assert.Equal(StreamKind.Sub, _factory.ForSlot(i).Stream));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(4)]
    public void ToggleOnOutOfRangeSlotIsIgnored(int slot)
    {
        _presenter.ToggleFullscreen(slot);
        Assert.False(_presenter.IsFullscreen);
    }

    [Fact]
    public void ToggleOnEmptySlotIsIgnored()
    {
        _presenter.NextPage();
        _changes = 0;

        _presenter.ToggleFullscreen(3);

        Assert.False(_presenter.IsFullscreen);
        Assert.Equal(4, _presenter.Slots.Count);
        Assert.Equal(0, _changes);
    }
}
