using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

/// <summary>
/// A tile that stays Stalled past <see cref="TileTimings.StallToFailedLimit"/> goes Failed and is retried with backoff,
/// while a frame during the stall still brings it back to Playing. Slot 0 is the stalled camera; slots 1 to 8 keep
/// receiving frames and must not be affected.
/// </summary>
public sealed class StallToFailedTests : IDisposable
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private static readonly TimeSpan Limit = TileTimings.DefaultStallToFailedLimit;

    private readonly ManualTimeProvider _time = new();
    private readonly FakeDecoderFactory _factory = new();
    private readonly CameraWall _wall;

    public StallToFailedTests()
    {
        _wall = new CameraWall(_factory, _time, Timings);
        _wall.SetCameras(Enumerable.Range(1, 9).Select(i => $"cam-{i}").ToArray());
        foreach (var decoder in _factory.Created)
        {
            decoder.EmitFrame();
        }
        Assert.All(_wall.Tiles, t => Assert.Equal(TileState.Playing, t.State));

        // Slot 0 gets no more frames; it stalls once the stall threshold has passed.
        Advance(Timings.StallThreshold);
        Assert.Equal(TileState.Stalled, Slot0.State);
    }

    public void Dispose() => _wall.Dispose();

    private WallTile Slot0 => _wall.Tiles[0];
    private FakeDecoder Decoder0 => _factory.ForSlot(0);

    /// <summary>Moves the clock in steps shorter than the stall threshold, feeding frames to slots 1 to 8 and ticking each step.</summary>
    private void Advance(TimeSpan total)
    {
        var step = TimeSpan.FromMilliseconds(500);
        while (total > TimeSpan.Zero)
        {
            var by = total < step ? total : step;
            _time.Advance(by);
            total -= by;
            for (var slot = 1; slot < CameraWall.MaxTiles; slot++)
            {
                _factory.ForSlot(slot).EmitFrame();
            }
            _wall.Tick();
        }
    }

    private void AssertOtherTilesUntouched()
    {
        for (var slot = 1; slot < CameraWall.MaxTiles; slot++)
        {
            var tile = _wall.Tiles[slot];
            var decoder = _factory.ForSlot(slot);
            Assert.Equal(TileState.Playing, tile.State);
            Assert.Equal($"cam-{slot + 1}", tile.CameraId);
            Assert.True(decoder.IsOpen);
            Assert.Equal(1, decoder.OpenCount);
        }
    }

    [Fact]
    public void LimitIsFifteenSeconds() => Assert.Equal(TimeSpan.FromSeconds(15), TileTimings.Default.StallToFailedLimit);

    [Fact]
    public void StalledJustUnderLimitStaysStalledWithDecoderOpen()
    {
        Advance(Limit - TimeSpan.FromMilliseconds(100));

        Assert.Equal(TileState.Stalled, Slot0.State);
        Assert.True(Decoder0.IsOpen);
        Assert.Equal(1, Decoder0.OpenCount);
        AssertOtherTilesUntouched();
    }

    [Fact]
    public void StalledPastLimitFailsClosesDecoderAndRetriesAfterBackoff()
    {
        var firstToken = Decoder0.LastToken;

        Advance(Limit);

        Assert.Equal(TileState.Failed, Slot0.State);
        Assert.Equal("stalled too long", Slot0.Machine.Reason);
        Assert.False(Decoder0.IsOpen);
        Assert.Equal(1, Slot0.Machine.FailedAttempts);
        AssertOtherTilesUntouched();

        // Still waiting for its backoff.
        Advance(Timings.RetryBaseDelay - TimeSpan.FromMilliseconds(100));
        Assert.Equal(TileState.Failed, Slot0.State);
        Assert.False(Decoder0.IsOpen);

        Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(TileState.Connecting, Slot0.State);
        Assert.True(Decoder0.IsOpen);
        Assert.Equal("cam-1", Decoder0.CameraId);
        Assert.Equal(2, Decoder0.OpenCount);
        Assert.NotEqual(firstToken, Decoder0.LastToken);

        Decoder0.EmitFrame();
        Assert.Equal(TileState.Playing, Slot0.State);
        Assert.Equal(0, Slot0.Machine.FailedAttempts);
        AssertOtherTilesUntouched();
    }

    [Fact]
    public void FrameDuringStallReturnsToPlayingAndResetsTheLimit()
    {
        Advance(TimeSpan.FromSeconds(10));
        Decoder0.EmitFrame();
        Assert.Equal(TileState.Playing, Slot0.State);

        // Stalls again; the limit counts from this new stall, not from the first one.
        Advance(Timings.StallThreshold);
        Assert.Equal(TileState.Stalled, Slot0.State);
        Advance(Limit - TimeSpan.FromMilliseconds(100));
        Assert.Equal(TileState.Stalled, Slot0.State);
        Assert.True(Decoder0.IsOpen);
        Assert.Equal(1, Decoder0.OpenCount);
        AssertOtherTilesUntouched();

        Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(TileState.Failed, Slot0.State);
        Assert.False(Decoder0.IsOpen);
        AssertOtherTilesUntouched();
    }
}
