using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

/// <summary>
/// A <see cref="TileStateMachine.StateChanged"/> subscriber runs while the wall is still assigning a camera
/// to the tile (the event is raised before the decoder is opened). If that subscriber releases, reassigns or
/// re-lays out the wall, the outer assign must not open a decoder for a tile that is no longer showing that camera.
/// </summary>
public sealed class AssignReentrancyTests : IDisposable
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private readonly ManualTimeProvider _time = new();
    private readonly FakeDecoderFactory _factory = new();
    private readonly CameraWall _wall;

    public AssignReentrancyTests()
    {
        _wall = new CameraWall(_factory, _time, Timings, layout: 4);
        _wall.SetCameras(Enumerable.Range(1, 6).Select(i => $"cam-{i}").ToArray());
    }

    public void Dispose() => _wall.Dispose();

    /// <summary>Runs <paramref name="action"/> once, from inside the tile's transition to Connecting with <paramref name="reason"/>.</summary>
    private void OnceOnConnecting(int slot, string reason, Action action)
    {
        var tile = _wall.Tiles[slot];
        var fired = false;
        tile.Machine.StateChanged += (_, e) =>
        {
            if (!fired && e.NewState == TileState.Connecting && e.Reason == reason)
            {
                fired = true;
                action();
            }
        };
    }

    /// <summary>Every decoder is open exactly when its tile is non-Idle, and shows the tile's camera and stream.</summary>
    private void AssertDecodersAgreeWithTiles()
    {
        foreach (var decoder in _factory.Created)
        {
            var tile = _wall.Tiles.Count > decoder.Slot ? _wall.Tiles[decoder.Slot] : null;
            var active = tile is not null && tile.State is not (TileState.Idle or TileState.Failed);
            Assert.Equal(active, decoder.IsOpen);
            if (decoder.IsOpen)
            {
                Assert.Equal(tile!.CameraId, decoder.CameraId);
                Assert.Equal(tile.Stream, decoder.Stream);
            }
        }
    }

    [Fact]
    public void ReleaseInsideConnectingCallbackOfAssignLeavesTileIdleAndClosed()
    {
        OnceOnConnecting(0, "assigned", () => _wall.SetCameras([]));

        _wall.NextPage();

        Assert.All(_wall.Tiles, t => Assert.Equal(TileState.Idle, t.State));
        Assert.Equal(0, _factory.OpenCount);
        AssertDecodersAgreeWithTiles();
    }

    [Fact]
    public void LayoutSwitchInsideConnectingCallbackThatReleasesTheTileLeavesItClosed()
    {
        // Page 2 assigns cam-5 to slot 0 and cam-6 to slot 1; switching to one tile from inside
        // slot 1's assign releases slot 1 while its outer assign is still running.
        var slot1 = _wall.Tiles[1];
        OnceOnConnecting(1, "assigned", () => _wall.SetLayout(1));

        _wall.NextPage();

        Assert.Equal(1, _wall.TileCount);
        Assert.Equal("cam-5", _wall.Tiles[0].CameraId);
        Assert.Equal(TileState.Connecting, _wall.Tiles[0].State);
        Assert.Equal(TileState.Idle, slot1.State);
        Assert.False(_factory.ForSlot(1).IsOpen);
        Assert.Equal(1, _factory.OpenCount);
        AssertDecodersAgreeWithTiles();
    }

    [Fact]
    public void LayoutSwitchInsideConnectingCallbackOfTheKeptTileOpensItOnce()
    {
        OnceOnConnecting(0, "assigned", () => _wall.SetLayout(1));
        var opensBefore = _factory.ForSlot(0).OpenCount;

        _wall.NextPage();

        Assert.Equal(1, _wall.TileCount);
        Assert.Equal("cam-5", _wall.Tiles[0].CameraId);
        Assert.True(_factory.ForSlot(0).IsOpen);
        Assert.Equal(opensBefore + 1, _factory.ForSlot(0).OpenCount);
        Assert.Equal(1, _factory.OpenCount);
        AssertDecodersAgreeWithTiles();

        _factory.ForSlot(0).EmitFrame();
        Assert.Equal(TileState.Playing, _wall.Tiles[0].State);
    }

    [Fact]
    public void ReassignInsideConnectingCallbackKeepsTheNewCameraOnTheDecoder()
    {
        OnceOnConnecting(0, "assigned", () => _wall.SetCameras(["x", "y"]));

        _wall.NextPage();

        Assert.Equal("x", _wall.Tiles[0].CameraId);
        Assert.Equal("x", _factory.ForSlot(0).CameraId);
        Assert.Equal("y", _wall.Tiles[1].CameraId);
        Assert.Equal(2, _factory.OpenCount);
        AssertDecodersAgreeWithTiles();

        // The token on the decoder is the one the tile honours.
        _factory.ForSlot(0).EmitFrame();
        Assert.Equal(TileState.Playing, _wall.Tiles[0].State);
    }

    [Fact]
    public void FullscreenInsideConnectingCallbackOfAnotherTileLeavesOnlyTheTargetOpen()
    {
        OnceOnConnecting(1, "assigned", () => _wall.EnterFullscreen(0));

        _wall.NextPage();

        Assert.Equal(0, _wall.FullscreenTile);
        Assert.Equal(StreamKind.Main, _factory.ForSlot(0).Stream);
        Assert.Equal(1, _factory.OpenCount);
        AssertDecodersAgreeWithTiles();
    }

    [Fact]
    public void FullscreenInsideConnectingCallbackOfFirstTileIsNotUndoneByTheOuterAssign()
    {
        OnceOnConnecting(0, "assigned", () => _wall.EnterFullscreen(0));

        _wall.NextPage();

        Assert.Equal(0, _wall.FullscreenTile);
        Assert.Equal("cam-5", _factory.ForSlot(0).CameraId);
        Assert.Equal(StreamKind.Main, _factory.ForSlot(0).Stream);
        Assert.Equal(1, _factory.OpenCount);
        AssertDecodersAgreeWithTiles();
    }

    [Fact]
    public void DisposeInsideConnectingCallbackOfAssignDoesNotThrowOrOpen()
    {
        OnceOnConnecting(0, "assigned", () => _wall.Dispose());

        _wall.NextPage();

        Assert.All(_factory.Created, d => Assert.True(d.IsDisposed));
        Assert.Equal(0, _factory.OpenCount);
    }

    [Fact]
    public void ReleaseInsideConnectingCallbackOfRetryLeavesTileIdleAndClosed()
    {
        var decoder = _factory.ForSlot(0);
        decoder.EmitError("boom");
        Assert.False(decoder.IsOpen);
        OnceOnConnecting(0, "retry", () => _wall.SetCameras([]));

        _time.Advance(Timings.RetryBaseDelay);
        _wall.Tick();

        Assert.All(_wall.Tiles, t => Assert.Equal(TileState.Idle, t.State));
        Assert.Equal(0, _factory.OpenCount);
        AssertDecodersAgreeWithTiles();
    }
}
