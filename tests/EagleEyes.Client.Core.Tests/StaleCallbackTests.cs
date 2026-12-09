using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

public sealed class StaleCallbackTests : IDisposable
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private static readonly string[] Cameras = Enumerable.Range(1, 20).Select(i => $"cam-{i:D2}").ToArray();

    private readonly ManualTimeProvider _time = new();
    private readonly FakeDecoderFactory _factory = new();
    private readonly CameraWall _wall;

    public StaleCallbackTests()
    {
        _wall = new CameraWall(_factory, _time, Timings);
        _wall.SetCameras(Cameras);
    }

    public void Dispose() => _wall.Dispose();

    private WallTile Slot0 => _wall.Tiles[0];

    [Fact]
    public void EachOpenGetsAFreshToken()
    {
        var decoder = _factory.ForSlot(0);
        var first = decoder.LastToken;
        _wall.NextPage();
        Assert.True(decoder.LastToken > first);
        Assert.NotEqual(0, first);
    }

    [Fact]
    public void StaleFrameAfterReopenDoesNotLeaveConnectingOrResetTimeout()
    {
        var decoder = _factory.ForSlot(0);
        var tokenA = decoder.LastToken;
        _wall.NextPage();
        Assert.Equal("cam-10", Slot0.CameraId);

        _time.Advance(TimeSpan.FromSeconds(9));
        decoder.EmitFrame(tokenA);
        Assert.Equal(TileState.Connecting, Slot0.State);

        _time.Advance(TimeSpan.FromSeconds(1));
        _wall.Tick();
        Assert.Equal(TileState.Failed, Slot0.State);
        Assert.Equal("connect timeout", Slot0.Machine.Reason);
    }

    [Fact]
    public void StaleErrorAfterReopenDoesNotFailNewCamera()
    {
        var decoder = _factory.ForSlot(0);
        var tokenA = decoder.LastToken;
        _wall.NextPage();

        decoder.EmitError("late failure", tokenA);

        Assert.Equal(TileState.Connecting, Slot0.State);
        Assert.Equal(0, Slot0.Machine.FailedAttempts);
    }

    [Fact]
    public void FrameWithCurrentTokenMovesNewCameraToPlaying()
    {
        var decoder = _factory.ForSlot(0);
        _wall.NextPage();

        decoder.EmitFrame(decoder.LastToken);

        Assert.Equal(TileState.Playing, Slot0.State);
    }

    [Fact]
    public void ErrorWithCurrentTokenStillFailsNewCamera()
    {
        var decoder = _factory.ForSlot(0);
        _wall.NextPage();

        decoder.EmitError("real failure", decoder.LastToken);

        Assert.Equal(TileState.Failed, Slot0.State);
    }

    [Fact]
    public void LateFrameAfterLayoutSwitchIsIgnored()
    {
        var decoder = _factory.ForSlot(5);
        var token = decoder.LastToken;
        _wall.SetLayout(4);
        _wall.SetLayout(9);
        _wall.NextPage();
        Assert.Equal("cam-15", _wall.Tiles[5].CameraId);

        decoder.EmitFrame(token);
        decoder.EmitError("late", token);

        Assert.Equal(TileState.Connecting, _wall.Tiles[5].State);
    }

    [Fact]
    public void LateFrameAfterPageFlipIsIgnoredAndOldCameraDoesNotLeak()
    {
        var decoder = _factory.ForSlot(3);
        var token = decoder.LastToken;
        _wall.NextPage();
        _time.Advance(TimeSpan.FromSeconds(5));

        decoder.EmitFrame(token);
        decoder.EmitError("late", token);

        Assert.Equal(TileState.Connecting, _wall.Tiles[3].State);
        Assert.Equal("cam-13", _wall.Tiles[3].CameraId);
    }

    [Fact]
    public void CallbackAfterSlotClosedIsIgnored()
    {
        _wall.SetCameras(["only-cam"]);
        var decoder = _factory.ForSlot(4);
        var token = decoder.LastToken;
        Assert.Equal(TileState.Idle, _wall.Tiles[4].State);

        decoder.EmitFrame(token);
        decoder.EmitError("late", token);

        Assert.Equal(TileState.Idle, _wall.Tiles[4].State);
        Assert.Equal(0, _wall.Tiles[4].Machine.FailedAttempts);
    }

    [Fact]
    public void StaleCallbacksWhileFullscreenDoNotAffectFullscreenTile()
    {
        var decoder = _factory.ForSlot(0);
        var gridToken = decoder.LastToken;
        _wall.EnterFullscreen(0);
        Assert.Equal(StreamKind.Main, Slot0.Stream);

        _time.Advance(TimeSpan.FromSeconds(9));
        decoder.EmitFrame(gridToken);
        decoder.EmitError("late", gridToken);
        Assert.Equal(TileState.Connecting, Slot0.State);

        _time.Advance(TimeSpan.FromSeconds(1));
        _wall.Tick();
        Assert.Equal(TileState.Failed, Slot0.State);
    }

    [Fact]
    public void StaleFrameFromOtherTileDoesNotAffectFullscreenTile()
    {
        var other = _factory.ForSlot(1);
        var otherToken = other.LastToken;
        _wall.EnterFullscreen(0);
        _factory.ForSlot(0).EmitFrame(_factory.ForSlot(0).LastToken);

        other.EmitError("late", otherToken);

        Assert.Equal(TileState.Playing, Slot0.State);
        Assert.Equal(TileState.Idle, _wall.Tiles[1].State);
    }

    [Fact]
    public void StaleFrameAfterRetryReopenIsIgnored()
    {
        var decoder = _factory.ForSlot(0);
        var first = decoder.LastToken;
        decoder.EmitError("boom", first);
        _time.Advance(TimeSpan.FromSeconds(1));
        _wall.Tick();
        Assert.Equal(TileState.Connecting, Slot0.State);
        Assert.NotEqual(first, decoder.LastToken);

        decoder.EmitFrame(first);

        Assert.Equal(TileState.Connecting, Slot0.State);
    }
}
