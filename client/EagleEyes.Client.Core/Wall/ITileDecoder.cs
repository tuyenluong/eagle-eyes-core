namespace EagleEyes.Client.Core.Wall;

/// <summary>
/// Decoder seam for one tile. The decoder technology is not chosen; an implementation is reused
/// across cameras: <see cref="Open"/> on a new camera replaces the previous stream without a new instance.
/// <para>
/// Events may be raised on any thread. The wall calls <see cref="Open"/>, <see cref="Close"/> and
/// <see cref="IDisposable.Dispose"/> while holding the lock its event handlers wait on, so those methods must not
/// block until an in-flight event handler returns; that would deadlock.
/// </para>
/// </summary>
public interface ITileDecoder : IDisposable
{
    /// <summary>
    /// Raised for every decoded frame. May be raised on a decoder thread, possibly after the stream was
    /// reopened; the event reports the token of the <see cref="Open"/> that produced the frame.
    /// </summary>
    event EventHandler<TileFrameEventArgs>? FrameDecoded;

    /// <summary>
    /// Raised when the stream fails. May be raised on a decoder thread; the event reports the token of the
    /// <see cref="Open"/> that failed.
    /// </summary>
    event EventHandler<TileDecoderErrorEventArgs>? Failed;

    /// <summary>
    /// Opens the stream of a camera, closing any stream already open. <paramref name="openToken"/> is unique
    /// per open of this slot and must be echoed in every event raised for this stream.
    /// </summary>
    void Open(string cameraId, StreamKind kind, long openToken);

    /// <summary>Closes the current stream. Safe to call when nothing is open.</summary>
    void Close();
}

/// <summary>Creates decoders. The wall calls it at most once per tile slot.</summary>
public interface ITileDecoderFactory
{
    ITileDecoder Create(int slotIndex);
}

/// <summary>Why a decoder stream failed.</summary>
public sealed class TileDecoderErrorEventArgs(string reason, long openToken) : EventArgs
{
    public string Reason { get; } = reason;
    public long OpenToken { get; } = openToken;
}

/// <summary>A decoded frame, tagged with the open that produced it.</summary>
public sealed class TileFrameEventArgs(long openToken) : EventArgs
{
    public long OpenToken { get; } = openToken;
}
