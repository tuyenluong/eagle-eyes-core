namespace EagleEyes.Client.Core.Wall;

/// <summary>
/// State of one tile. Every transition is an explicit method that returns <c>false</c> and leaves the
/// state unchanged when it is not valid from the current state. Decoder callbacks can arrive late from
/// another thread (a frame after a release), so a rejected transition is a normal outcome, not an exception.
/// Time-based transitions (stall, connect timeout, stalled too long) happen in <see cref="Tick"/>.
/// </summary>
public sealed class TileStateMachine(TimeProvider time, TileTimings timings)
{
    private readonly Lock _gate = new();
    private DateTimeOffset _enteredAt;
    private DateTimeOffset _lastFrameAt;

    public TileState State { get; private set; } = TileState.Idle;
    public string? Reason { get; private set; }
    public string? CameraId { get; private set; }
    public StreamKind Stream { get; private set; }
    public int FailedAttempts { get; private set; }
    public DateTimeOffset? NextRetryAt { get; private set; }

    public event EventHandler<TileStateChangedEventArgs>? StateChanged;

    /// <summary>Idle to Connecting.</summary>
    public bool Assign(string cameraId, StreamKind kind)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cameraId);
        return Transition(s => s == TileState.Idle, TileState.Connecting, "assigned", () =>
        {
            CameraId = cameraId;
            Stream = kind;
            FailedAttempts = 0;
        });
    }

    /// <summary>Connecting or Stalled to Playing; in Playing it only refreshes the stall clock.</summary>
    public bool OnFrame()
    {
        TileStateChangedEventArgs? change;
        lock (_gate)
        {
            if (State == TileState.Playing)
            {
                _lastFrameAt = time.GetUtcNow();
                return true;
            }
            if (State is not (TileState.Connecting or TileState.Stalled))
            {
                return false;
            }
            change = SetLocked(TileState.Playing, "frame received");
            FailedAttempts = 0;
            NextRetryAt = null;
        }
        Raise(change);
        return true;
    }

    /// <summary>Connecting, Playing or Stalled to Failed.</summary>
    public bool OnError(string reason) => Fail(reason);

    /// <summary>Failed to Connecting, only once the backoff has elapsed.</summary>
    public bool Retry() => Transition(
        s => s == TileState.Failed && NextRetryAt is { } due && time.GetUtcNow() >= due,
        TileState.Connecting,
        "retry",
        null);

    /// <summary>Any non-Idle state to Idle.</summary>
    public bool Release() => Transition(s => s != TileState.Idle, TileState.Idle, "released", () =>
    {
        CameraId = null;
        FailedAttempts = 0;
        NextRetryAt = null;
    });

    /// <summary>Applies time-based transitions. Returns true if the state changed.</summary>
    public bool Tick()
    {
        TileStateChangedEventArgs? change = null;
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (State == TileState.Playing && now - _lastFrameAt >= timings.StallThreshold)
            {
                change = SetLocked(TileState.Stalled, "no frame within stall threshold");
            }
            else if (State == TileState.Connecting && now - _enteredAt >= timings.ConnectTimeout)
            {
                change = FailLocked("connect timeout");
            }
            else if (State == TileState.Stalled && now - _enteredAt >= timings.StallToFailedLimit)
            {
                change = FailLocked("stalled too long");
            }
        }
        Raise(change);
        return change is not null;
    }

    /// <summary>Delay before retry number <paramref name="attempt"/> (1-based): base doubled per attempt, capped.</summary>
    public TimeSpan BackoffFor(int attempt)
    {
        var shift = Math.Clamp(attempt - 1, 0, 30);
        var ticks = Math.Min(timings.RetryBaseDelay.Ticks * (1L << shift), timings.RetryMaxDelay.Ticks);
        return TimeSpan.FromTicks(ticks);
    }

    private bool Fail(string reason)
    {
        TileStateChangedEventArgs? change;
        lock (_gate)
        {
            if (State is not (TileState.Connecting or TileState.Playing or TileState.Stalled))
            {
                return false;
            }
            change = FailLocked(reason);
        }
        Raise(change);
        return true;
    }

    private TileStateChangedEventArgs FailLocked(string reason)
    {
        var change = SetLocked(TileState.Failed, reason);
        FailedAttempts++;
        NextRetryAt = _enteredAt + BackoffFor(FailedAttempts);
        return change;
    }

    private bool Transition(Func<TileState, bool> allowed, TileState next, string reason, Action? apply)
    {
        TileStateChangedEventArgs change;
        lock (_gate)
        {
            if (!allowed(State))
            {
                return false;
            }
            apply?.Invoke();
            change = SetLocked(next, reason);
        }
        Raise(change);
        return true;
    }

    private TileStateChangedEventArgs SetLocked(TileState next, string reason)
    {
        var old = State;
        State = next;
        Reason = reason;
        _enteredAt = time.GetUtcNow();
        if (next == TileState.Playing)
        {
            _lastFrameAt = _enteredAt;
        }
        return new TileStateChangedEventArgs(old, next, reason);
    }

    // Raised outside the lock so a handler can call back into this machine.
    private void Raise(TileStateChangedEventArgs? change)
    {
        if (change is not null)
        {
            StateChanged?.Invoke(this, change);
        }
    }
}
