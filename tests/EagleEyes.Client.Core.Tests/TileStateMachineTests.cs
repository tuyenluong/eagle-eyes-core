using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

public class TileStateMachineTests
{
    private static readonly TileTimings Timings = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(8));

    private readonly ManualTimeProvider _time = new();
    private readonly List<TileStateChangedEventArgs> _events = [];

    private TileStateMachine NewMachine()
    {
        var machine = new TileStateMachine(_time, Timings);
        machine.StateChanged += (_, e) => _events.Add(e);
        return machine;
    }

    /// <summary>Drives a fresh machine into the named state through valid transitions only.</summary>
    private TileStateMachine In(TileState state)
    {
        var m = NewMachine();
        if (state == TileState.Idle) return m;
        Assert.True(m.Assign("cam-1", StreamKind.Sub));
        if (state == TileState.Connecting) return m;
        if (state == TileState.Failed)
        {
            Assert.True(m.OnError("decoder error"));
            return m;
        }
        Assert.True(m.OnFrame());
        if (state == TileState.Playing) return m;
        _time.Advance(Timings.StallThreshold);
        Assert.True(m.Tick());
        Assert.Equal(TileState.Stalled, m.State);
        return m;
    }

    private void AssertLastChange(TileState from, TileState to)
    {
        var last = _events[^1];
        Assert.Equal(from, last.OldState);
        Assert.Equal(to, last.NewState);
        Assert.False(string.IsNullOrEmpty(last.Reason));
    }

    [Fact]
    public void IdleToConnectingOnAssign()
    {
        var m = In(TileState.Idle);
        Assert.True(m.Assign("cam-1", StreamKind.Main));
        Assert.Equal(TileState.Connecting, m.State);
        Assert.Equal("cam-1", m.CameraId);
        Assert.Equal(StreamKind.Main, m.Stream);
        AssertLastChange(TileState.Idle, TileState.Connecting);
    }

    [Fact]
    public void ConnectingToPlayingOnFirstFrame()
    {
        var m = In(TileState.Connecting);
        Assert.True(m.OnFrame());
        Assert.Equal(TileState.Playing, m.State);
        AssertLastChange(TileState.Connecting, TileState.Playing);
    }

    [Fact]
    public void PlayingToStalledWhenNoFrameForThreshold()
    {
        var m = In(TileState.Playing);
        _time.Advance(Timings.StallThreshold - TimeSpan.FromMilliseconds(1));
        Assert.False(m.Tick());
        Assert.Equal(TileState.Playing, m.State);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(m.Tick());
        Assert.Equal(TileState.Stalled, m.State);
        AssertLastChange(TileState.Playing, TileState.Stalled);
    }

    [Fact]
    public void FramesKeepPlayingTileFromStalling()
    {
        var m = In(TileState.Playing);
        for (var i = 0; i < 10; i++)
        {
            _time.Advance(TimeSpan.FromSeconds(2));
            Assert.True(m.OnFrame());
            Assert.False(m.Tick());
        }
        Assert.Equal(TileState.Playing, m.State);
    }

    [Fact]
    public void StalledToPlayingWhenFramesReturn()
    {
        var m = In(TileState.Stalled);
        Assert.True(m.OnFrame());
        Assert.Equal(TileState.Playing, m.State);
        AssertLastChange(TileState.Stalled, TileState.Playing);
        _time.Advance(Timings.StallThreshold - TimeSpan.FromMilliseconds(1));
        Assert.False(m.Tick());
    }

    [Theory]
    [InlineData(TileState.Connecting)]
    [InlineData(TileState.Playing)]
    [InlineData(TileState.Stalled)]
    public void DecoderErrorFails(TileState from)
    {
        var m = In(from);
        Assert.True(m.OnError("decoder error"));
        Assert.Equal(TileState.Failed, m.State);
        Assert.Equal("decoder error", m.Reason);
        AssertLastChange(from, TileState.Failed);
        Assert.Equal("decoder error", _events[^1].Reason);
    }

    [Fact]
    public void ConnectTimeoutFails()
    {
        var m = In(TileState.Connecting);
        _time.Advance(Timings.ConnectTimeout - TimeSpan.FromMilliseconds(1));
        Assert.False(m.Tick());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(m.Tick());
        Assert.Equal(TileState.Failed, m.State);
        Assert.Equal("connect timeout", m.Reason);
        AssertLastChange(TileState.Connecting, TileState.Failed);
    }

    [Fact]
    public void FailedToConnectingOnlyAfterBackoff()
    {
        var m = In(TileState.Failed);
        Assert.False(m.Retry());
        _time.Advance(Timings.RetryBaseDelay - TimeSpan.FromMilliseconds(1));
        Assert.False(m.Retry());
        _time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(m.Retry());
        Assert.Equal(TileState.Connecting, m.State);
        AssertLastChange(TileState.Failed, TileState.Connecting);
    }

    [Fact]
    public void BackoffDoublesAndIsCapped()
    {
        var m = In(TileState.Failed);
        var expected = new[] { 1, 2, 4, 8, 8 };
        for (var attempt = 0; attempt < expected.Length; attempt++)
        {
            Assert.Equal(attempt + 1, m.FailedAttempts);
            Assert.Equal(_time.GetUtcNow() + TimeSpan.FromSeconds(expected[attempt]), m.NextRetryAt);
            _time.Advance(TimeSpan.FromSeconds(expected[attempt]));
            Assert.True(m.Retry());
            Assert.True(m.OnError("still down"));
        }
    }

    [Fact]
    public void PlayingResetsFailedAttempts()
    {
        var m = In(TileState.Failed);
        _time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(m.Retry());
        Assert.True(m.OnFrame());
        Assert.Equal(0, m.FailedAttempts);
    }

    [Theory]
    [InlineData(TileState.Connecting)]
    [InlineData(TileState.Playing)]
    [InlineData(TileState.Stalled)]
    [InlineData(TileState.Failed)]
    public void ReleaseGoesIdle(TileState from)
    {
        var m = In(from);
        Assert.True(m.Release());
        Assert.Equal(TileState.Idle, m.State);
        Assert.Null(m.CameraId);
        AssertLastChange(from, TileState.Idle);
    }

    [Theory]
    [InlineData(TileState.Connecting)]
    [InlineData(TileState.Playing)]
    [InlineData(TileState.Stalled)]
    [InlineData(TileState.Failed)]
    public void AssignRejectedUnlessIdle(TileState from) => AssertRejected(from, m => m.Assign("cam-2", StreamKind.Sub));

    [Theory]
    [InlineData(TileState.Idle)]
    [InlineData(TileState.Failed)]
    public void FrameRejectedWhenIdleOrFailed(TileState from) => AssertRejected(from, m => m.OnFrame());

    [Theory]
    [InlineData(TileState.Idle)]
    [InlineData(TileState.Failed)]
    public void ErrorRejectedWhenIdleOrFailed(TileState from) => AssertRejected(from, m => m.OnError("late"));

    [Theory]
    [InlineData(TileState.Idle)]
    [InlineData(TileState.Connecting)]
    [InlineData(TileState.Playing)]
    [InlineData(TileState.Stalled)]
    public void RetryRejectedUnlessFailed(TileState from)
    {
        _time.Advance(TimeSpan.FromHours(1));
        AssertRejected(from, m => m.Retry());
    }

    [Fact]
    public void ReleaseRejectedWhenIdle() => AssertRejected(TileState.Idle, m => m.Release());

    [Fact]
    public void StalledDoesNotFailOrStallAgainOnTickBeforeLimit()
    {
        var m = In(TileState.Stalled);
        _time.Advance(Timings.StallToFailedLimit - TimeSpan.FromMilliseconds(1));
        AssertRejected(TileState.Stalled, _ => m.Tick(), m);
    }

    [Fact]
    public void StalledPastLimitFailsAndSchedulesRetry()
    {
        var m = In(TileState.Stalled);
        _time.Advance(Timings.StallToFailedLimit);

        Assert.True(m.Tick());

        Assert.Equal(TileState.Failed, m.State);
        Assert.Equal("stalled too long", m.Reason);
        AssertLastChange(TileState.Stalled, TileState.Failed);
        Assert.Equal(1, m.FailedAttempts);
        Assert.Equal(_time.GetUtcNow() + Timings.RetryBaseDelay, m.NextRetryAt);
    }

    private void AssertRejected(TileState from, Func<TileStateMachine, bool> transition, TileStateMachine? existing = null)
    {
        var m = existing ?? In(from);
        var eventsBefore = _events.Count;
        var cameraBefore = m.CameraId;
        Assert.False(transition(m));
        Assert.Equal(from, m.State);
        Assert.Equal(cameraBefore, m.CameraId);
        Assert.Equal(eventsBefore, _events.Count);
    }
}
