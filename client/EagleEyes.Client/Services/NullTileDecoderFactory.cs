using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Services;

/// <summary>
/// Placeholder until a real decoder is chosen: tiles open, never receive frames, and so end up
/// Failed after the connect timeout and keep retrying. Replace with a real factory.
/// </summary>
public sealed class NullTileDecoderFactory : ITileDecoderFactory
{
    public ITileDecoder Create(int slotIndex) => new NullTileDecoder();

    private sealed class NullTileDecoder : ITileDecoder
    {
        // Never raised: this decoder produces no frames and no errors.
        public event EventHandler<TileFrameEventArgs>? FrameDecoded { add { } remove { } }
        public event EventHandler<TileDecoderErrorEventArgs>? Failed { add { } remove { } }

        public void Open(string cameraId, StreamKind kind, long openToken) { }
        public void Close() { }
        public void Dispose() { }
    }
}
