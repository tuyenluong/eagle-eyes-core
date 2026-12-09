namespace EagleEyes.Client.Core.Wall;

/// <summary>Lifecycle of one wall tile. Transitions are owned by <see cref="TileStateMachine"/>.</summary>
public enum TileState
{
    /// <summary>No camera assigned; the decoder stream is closed.</summary>
    Idle,
    /// <summary>A camera is assigned and the stream is opening; no frame yet.</summary>
    Connecting,
    /// <summary>Frames are arriving within the stall threshold.</summary>
    Playing,
    /// <summary>Was playing, but no frame arrived within the stall threshold.</summary>
    Stalled,
    /// <summary>Decoder error or connect timeout; waits for its backoff before a retry.</summary>
    Failed,
}

/// <summary>Which stream of a camera a tile decodes.</summary>
public enum StreamKind
{
    /// <summary>Low-resolution stream used in the multi-tile wall.</summary>
    Sub,
    /// <summary>Full-resolution stream used in fullscreen.</summary>
    Main,
}

/// <summary>Raised on every state change of a tile.</summary>
public sealed class TileStateChangedEventArgs(TileState oldState, TileState newState, string? reason) : EventArgs
{
    public TileState OldState { get; } = oldState;
    public TileState NewState { get; } = newState;
    public string? Reason { get; } = reason;
}

/// <summary>Timing rules for a tile. All durations are measured with the injected <see cref="TimeProvider"/>.</summary>
public sealed record TileTimings(
    TimeSpan StallThreshold,
    TimeSpan ConnectTimeout,
    TimeSpan RetryBaseDelay,
    TimeSpan RetryMaxDelay)
{
    public static TileTimings Default { get; } = new(
        StallThreshold: TimeSpan.FromSeconds(3),
        ConnectTimeout: TimeSpan.FromSeconds(10),
        RetryBaseDelay: TimeSpan.FromSeconds(1),
        RetryMaxDelay: TimeSpan.FromSeconds(30));
}
