using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

public sealed class CameraWallTests : IDisposable
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private static readonly string[] TwentyCameras = Enumerable.Range(1, 20).Select(i => $"cam-{i:D2}").ToArray();

    private readonly ManualTimeProvider _time = new();
    private readonly FakeDecoderFactory _factory = new();
    private readonly CameraWall _wall;

    public CameraWallTests()
    {
        _wall = new CameraWall(_factory, _time, Timings);
        _wall.SetCameras(TwentyCameras);
    }

    public void Dispose() => _wall.Dispose();

    private void FrameToAllOpen()
    {
        foreach (var d in _factory.Created)
        {
            d.EmitFrame();
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(6)]
    [InlineData(16)]
    [InlineData(-1)]
    public void LayoutOtherThanOneFourNineRejected(int tiles)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _wall.SetLayout(tiles));
        Assert.Throws<ArgumentOutOfRangeException>(() => new CameraWall(_factory, _time, Timings, tiles));
        Assert.Equal(9, _wall.TileCount);
    }

    [Fact]
    public void FirstPageAssignsNineCamerasOnSubStream()
    {
        Assert.Equal(9, _factory.Created.Count);
        Assert.Equal(9, _factory.OpenCount);
        for (var i = 0; i < 9; i++)
        {
            var tile = _wall.Tiles[i];
            Assert.Equal(TwentyCameras[i], tile.CameraId);
            Assert.Equal(StreamKind.Sub, tile.Stream);
            Assert.Equal(TileState.Connecting, tile.State);
            Assert.Equal(TwentyCameras[i], _factory.ForSlot(i).CameraId);
        }
        FrameToAllOpen();
        Assert.All(_wall.Tiles, t => Assert.Equal(TileState.Playing, t.State));
    }

    [Fact]
    public void LastPartialPageReleasesUnusedSlots()
    {
        _wall.GoToPage(2);
        Assert.Equal(3, _wall.PageCount);
        Assert.Equal(2, _factory.OpenCount);
        Assert.Equal("cam-19", _wall.Tiles[0].CameraId);
        Assert.Equal("cam-20", _wall.Tiles[1].CameraId);
        Assert.All(_wall.Tiles.Skip(2), t => Assert.Equal(TileState.Idle, t.State));
    }

    [Fact]
    public void OneFailedTileDoesNotStopTheOtherEight()
    {
        FrameToAllOpen();
        var dead = _factory.ForSlot(4);
        dead.EmitError("stream refused");

        Assert.Equal(TileState.Failed, _wall.Tiles[4].State);
        Assert.Equal("stream refused", _wall.Tiles[4].Machine.Reason);
        Assert.False(dead.IsOpen);

        var transitionsOnOthers = 0;
        foreach (var t in _wall.Tiles.Where(t => t.Index != 4))
        {
            t.Machine.StateChanged += (_, _) => transitionsOnOthers++;
        }

        for (var second = 0; second < 30; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            FrameToAllOpen();
            _wall.Tick();
            if (_wall.Tiles[4].State == TileState.Connecting)
            {
                dead.EmitError("stream refused");
            }
        }

        Assert.Equal(0, transitionsOnOthers);
        Assert.All(_wall.Tiles.Where(t => t.Index != 4), t => Assert.Equal(TileState.Playing, t.State));
        Assert.Equal(TileState.Failed, _wall.Tiles[4].State);
        Assert.True(dead.OpenCount > 1, "the dead tile should have been retried");
        Assert.Equal(9, _factory.Created.Count);
    }

    [Fact]
    public void FailedTileRecoversAfterBackoff()
    {
        var decoder = _factory.ForSlot(0);
        decoder.EmitError("decoder error");
        _time.Advance(Timings.RetryBaseDelay);
        _wall.Tick();
        Assert.Equal(TileState.Connecting, _wall.Tiles[0].State);
        Assert.True(decoder.IsOpen);
        decoder.EmitFrame();
        Assert.Equal(TileState.Playing, _wall.Tiles[0].State);
    }

    [Fact]
    public void ConnectTimeoutFailsOnlyTheSilentTile()
    {
        foreach (var d in _factory.Created.Where(d => d.Slot != 7))
        {
            d.EmitFrame();
        }
        for (var second = 0; second < 10; second++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            foreach (var d in _factory.Created.Where(d => d.Slot != 7))
            {
                d.EmitFrame();
            }
            _wall.Tick();
        }
        Assert.Equal(TileState.Failed, _wall.Tiles[7].State);
        Assert.Equal("connect timeout", _wall.Tiles[7].Machine.Reason);
        Assert.All(_wall.Tiles.Where(t => t.Index != 7), t => Assert.Equal(TileState.Playing, t.State));
    }

    [Fact]
    public void StallAndRecoveryOnTheWall()
    {
        FrameToAllOpen();
        _time.Advance(Timings.StallThreshold);
        foreach (var d in _factory.Created.Where(d => d.Slot != 2))
        {
            d.EmitFrame();
        }
        _wall.Tick();
        Assert.Equal(TileState.Stalled, _wall.Tiles[2].State);
        Assert.Equal(8, _wall.Tiles.Count(t => t.State == TileState.Playing));

        _factory.ForSlot(2).EmitFrame();
        Assert.Equal(TileState.Playing, _wall.Tiles[2].State);
    }

    [Fact]
    public void FiftyLayoutSwitchesRecycleDecoders()
    {
        int[] layouts = [1, 4, 9];
        for (var i = 0; i < 50; i++)
        {
            var layout = layouts[i % layouts.Length];
            _wall.SetLayout(layout);
            FrameToAllOpen();
            Assert.Equal(layout, _wall.Tiles.Count);
            Assert.Equal(layout, _factory.OpenCount);
            Assert.True(_factory.Created.Count <= CameraWall.MaxTiles);
        }
        Assert.Equal(CameraWall.MaxTiles, _factory.Created.Count);
        Assert.Equal(_wall.TileCount, _factory.OpenCount);
        Assert.DoesNotContain(_factory.Created, d => d.IsDisposed);
    }

    [Fact]
    public void FiftyPageFlipsRecycleDecoders()
    {
        for (var i = 0; i < 50; i++)
        {
            _wall.NextPage();
            FrameToAllOpen();
            var first = _wall.PageIndex * 9;
            var expectedOpen = Math.Min(9, TwentyCameras.Length - first);
            Assert.Equal(expectedOpen, _factory.OpenCount);
            Assert.Equal(TwentyCameras[first], _wall.Tiles[0].CameraId);
        }
        for (var i = 0; i < 50; i++)
        {
            _wall.PreviousPage();
        }
        Assert.Equal(9, _factory.Created.Count);
        Assert.Equal(0, _wall.PageIndex);
        Assert.Equal(9, _factory.OpenCount);
    }

    [Fact]
    public void LayoutSwitchStartsAtThePageHoldingTheFirstVisibleCamera()
    {
        _wall.SetLayout(1);
        _wall.GoToPage(13);
        Assert.Equal("cam-14", _wall.Tiles[0].CameraId);
        _wall.SetLayout(4);
        Assert.Equal(3, _wall.PageIndex);
        Assert.Equal("cam-13", _wall.Tiles[0].CameraId);
        _wall.SetLayout(9);
        Assert.Equal(1, _wall.PageIndex);
        Assert.Equal("cam-10", _wall.Tiles[0].CameraId);
    }

    [Fact]
    public void ShowingTheSameCameraAgainDoesNotReopen()
    {
        var opensBefore = _factory.Created.Sum(d => d.OpenCount);
        _wall.SetLayout(9);
        _wall.GoToPage(0);
        Assert.Equal(opensBefore, _factory.Created.Sum(d => d.OpenCount));
    }

    [Fact]
    public void FullscreenUsesMainStreamAndReleasesOtherTiles()
    {
        FrameToAllOpen();
        _wall.EnterFullscreen(5);

        Assert.Equal(5, _wall.FullscreenTile);
        var target = _wall.Tiles[5];
        Assert.Equal(TwentyCameras[5], target.CameraId);
        Assert.Equal(StreamKind.Main, target.Stream);
        Assert.Equal(TileState.Connecting, target.State);
        Assert.Equal(1, _factory.OpenCount);
        Assert.Equal(StreamKind.Main, _factory.ForSlot(5).Stream);
        Assert.All(_wall.Tiles.Where(t => t.Index != 5), t => Assert.Equal(TileState.Idle, t.State));

        _wall.ExitFullscreen();
        Assert.Null(_wall.FullscreenTile);
        Assert.Equal(9, _factory.OpenCount);
        Assert.All(_wall.Tiles, t => Assert.Equal(StreamKind.Sub, t.Stream));
    }

    [Fact]
    public void FiftyFullscreenRoundTripsCreateNoDecoder()
    {
        for (var i = 0; i < 50; i++)
        {
            var tile = i % 9;
            _wall.EnterFullscreen(tile);
            _factory.ForSlot(tile).EmitFrame();
            Assert.Equal(TileState.Playing, _wall.Tiles[tile].State);
            Assert.Equal(1, _factory.OpenCount);
            _wall.ExitFullscreen();
            FrameToAllOpen();
        }
        Assert.Equal(9, _factory.Created.Count);
        Assert.Equal(9, _factory.OpenCount);
        for (var i = 0; i < 9; i++)
        {
            Assert.Equal(StreamKind.Sub, _wall.Tiles[i].Stream);
            Assert.Equal(StreamKind.Sub, _factory.ForSlot(i).Stream);
            Assert.Equal(TwentyCameras[i], _factory.ForSlot(i).CameraId);
            Assert.Equal(TileState.Playing, _wall.Tiles[i].State);
        }
    }

    [Fact]
    public void FullscreenOnEmptyTileIsRejected()
    {
        _wall.GoToPage(2);
        Assert.Throws<InvalidOperationException>(() => _wall.EnterFullscreen(5));
        Assert.Throws<ArgumentOutOfRangeException>(() => _wall.EnterFullscreen(9));
        Assert.Null(_wall.FullscreenTile);
    }

    [Fact]
    public void DisposeClosesAndDisposesEveryDecoder()
    {
        _wall.Dispose();
        Assert.All(_factory.Created, d => Assert.True(d.IsDisposed));
        Assert.Equal(0, _factory.OpenCount);
    }
}
