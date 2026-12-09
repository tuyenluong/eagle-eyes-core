namespace EagleEyes.Client.Core.Wall;

/// <summary>
/// Decoder seam for one tile. The decoder technology is not chosen; an implementation is reused
/// across cameras: <see cref="Open"/> on a new camera replaces the previous stream without a new instance.
/// </summary>
public interface ITileDecoder : IDisposable
{
    /// <summary>Raised for every decoded frame. May be raised on a decoder thread.</summary>
    event EventHandler? FrameDecoded;

    /// <summary>Raised when the stream fails. May be raised on a decoder thread.</summary>
    event EventHandler<TileDecoderErrorEventArgs>? Failed;

    /// <summary>Opens the stream of a camera, closing any stream already open.</summary>
    void Open(string cameraId, StreamKind kind);

    /// <summary>Closes the current stream. Safe to call when nothing is open.</summary>
    void Close();
}

/// <summary>Creates decoders. The wall calls it at most once per tile slot.</summary>
public interface ITileDecoderFactory
{
    ITileDecoder Create(int slotIndex);
}

/// <summary>Why a decoder stream failed.</summary>
public sealed class TileDecoderErrorEventArgs(string reason) : EventArgs
{
    public string Reason { get; } = reason;
}
