namespace EagleEyes.Client.Models;

/// <summary>State of the connection to the backend.</summary>
public enum ConnectionState
{
    /// <summary>First attempt since the client started; nothing known yet.</summary>
    Connecting,
    /// <summary>The last call succeeded.</summary>
    Connected,
    /// <summary>A call failed after having been connected; retrying with backoff.</summary>
    Reconnecting,
    /// <summary>Never connected, or failed repeatedly; retries continue in the background.</summary>
    Disconnected,
}

/// <summary>Immutable view of the connection, published by the connection monitor.</summary>
public sealed record ConnectionSnapshot(
    ConnectionState State,
    string? LastError,
    int FailedAttempts,
    DateTimeOffset? NextRetryAt,
    DateTimeOffset? LastConnectedAt,
    IReadOnlyList<CameraInfo> Cameras);
