using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

/// <summary>
/// A decoder may call back into the wall from inside its own error or frame callback
/// (for example a UI handler that switches layout or closes the wall). That must neither throw nor corrupt state.
/// </summary>
public sealed class ReentrancyTests : IDisposable
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private readonly ManualTimeProvider _time = new();
    private readonly FakeDecoderFactory _factory = new();
    private readonly CameraWall _wall;

    public ReentrancyTests()
    {
        _wall = new CameraWall(_factory, _time, Timings, layout: 4);
        _wall.SetCameras(Enumerable.Range(1, 6).Select(i => $"cam-{i}").ToArray());
    }

    public void Dispose() => _wall.Dispose();

    [Fact]
    public void LayoutSwitchInsideErrorCallbackLeavesConsistentState()
    {
        var decoder = _factory.ForSlot(1);
        decoder.Failed += (_, _) => _wall.SetLayout(1);

        decoder.EmitError("boom");

        Assert.Equal(1, _wall.TileCount);
        Assert.Equal(1, _factory.OpenCount);
        Assert.Equal("cam-1", _wall.Tiles[0].CameraId);
        Assert.False(decoder.IsOpen);
        Assert.Equal(TileState.Connecting, _wall.Tiles[0].State);
    }

    [Fact]
    public void ReleaseInsideErrorCallbackLeavesTileIdleAndClosed()
    {
        var decoder = _factory.ForSlot(0);
        decoder.Failed += (_, _) => _wall.SetCameras([]);

        decoder.EmitError("boom");

        Assert.All(_wall.Tiles, t => Assert.Equal(TileState.Idle, t.State));
        Assert.Equal(0, _factory.OpenCount);
    }

    [Fact]
    public void RetryInsideErrorCallbackReopensWithFreshToken()
    {
        var decoder = _factory.ForSlot(0);
        var firstToken = decoder.LastToken;
        decoder.Failed += (_, _) =>
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            _wall.Tick();
        };

        decoder.EmitError("boom");

        Assert.Equal(TileState.Connecting, _wall.Tiles[0].State);
        Assert.True(decoder.IsOpen);
        Assert.NotEqual(firstToken, decoder.LastToken);

        decoder.EmitFrame();
        Assert.Equal(TileState.Playing, _wall.Tiles[0].State);
    }

    [Fact]
    public void EnterFullscreenInsideErrorCallbackOfAnotherTileWorks()
    {
        var decoder = _factory.ForSlot(3);
        decoder.Failed += (_, _) => _wall.EnterFullscreen(0);

        decoder.EmitError("boom");

        Assert.Equal(0, _wall.FullscreenTile);
        Assert.Equal(StreamKind.Main, _factory.ForSlot(0).Stream);
        Assert.Equal(1, _factory.OpenCount);
    }

    [Fact]
    public void DisposeInsideErrorCallbackDoesNotThrow()
    {
        var decoder = _factory.ForSlot(0);
        decoder.Failed += (_, _) => _wall.Dispose();

        decoder.EmitError("boom");

        Assert.All(_factory.Created, d => Assert.True(d.IsDisposed));
        Assert.Equal(0, _factory.OpenCount);
    }

    [Fact]
    public void LayoutSwitchInsideFrameCallbackLeavesConsistentState()
    {
        var decoder = _factory.ForSlot(2);
        decoder.FrameDecoded += (_, _) => _wall.SetLayout(1);

        decoder.EmitFrame();

        Assert.Equal(1, _wall.TileCount);
        Assert.Equal(1, _factory.OpenCount);
        Assert.Equal(TileState.Connecting, _wall.Tiles[0].State);
    }

    [Fact]
    public void ErrorCallbackReplayedAfterReentrantCloseIsIgnored()
    {
        var decoder = _factory.ForSlot(0);
        var token = decoder.LastToken;
        decoder.Failed += (_, _) => _wall.SetCameras([]);
        decoder.EmitError("boom");

        decoder.EmitError("late", token);
        decoder.EmitFrame(token);

        Assert.Equal(TileState.Idle, _wall.Tiles[0].State);
    }

    [Fact]
    public void PresenterToggleInsideFrameCallbackWorks()
    {
        using var presenter = new CameraWallPresenter(_factory, _time, Timings, layout: 4);
        presenter.SetCameras([new WallCamera("a", "A"), new WallCamera("b", "B")]);
        var decoder = _factory.Created.Last(d => d.Slot == 1);
        decoder.FrameDecoded += (_, _) => presenter.ToggleFullscreen(1);

        decoder.EmitFrame();

        Assert.Equal(1, presenter.FullscreenSlot);
        Assert.Equal("b", Assert.Single(presenter.Slots).CameraId);
    }
}
