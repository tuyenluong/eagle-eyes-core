using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.Core.Tests;

/// <summary>A clock that only moves when the test advances it.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

internal sealed class FakeDecoder(int slot) : ITileDecoder
{
    public int Slot { get; } = slot;
    public bool IsOpen { get; private set; }
    public bool IsDisposed { get; private set; }
    public string? CameraId { get; private set; }
    public StreamKind Stream { get; private set; }
    public int OpenCount { get; private set; }

    /// <summary>Token of the latest open; stays set after <see cref="Close"/> so a test can replay it as a late callback.</summary>
    public long LastToken { get; private set; }

    public event EventHandler<TileFrameEventArgs>? FrameDecoded;
    public event EventHandler<TileDecoderErrorEventArgs>? Failed;

    public void Open(string cameraId, StreamKind kind, long openToken)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        IsOpen = true;
        CameraId = cameraId;
        Stream = kind;
        OpenCount++;
        LastToken = openToken;
    }

    public void Close()
    {
        IsOpen = false;
        CameraId = null;
    }

    public void Dispose() => IsDisposed = true;

    public void EmitFrame()
    {
        if (IsOpen)
        {
            FrameDecoded?.Invoke(this, new TileFrameEventArgs(LastToken));
        }
    }

    /// <summary>Raises a frame callback with any token, open or not, as a late decoder thread would.</summary>
    public void EmitFrame(long token) => FrameDecoded?.Invoke(this, new TileFrameEventArgs(token));

    public void EmitError(string reason) => Failed?.Invoke(this, new TileDecoderErrorEventArgs(reason, LastToken));

    public void EmitError(string reason, long token) => Failed?.Invoke(this, new TileDecoderErrorEventArgs(reason, token));
}

internal sealed class FakeDecoderFactory : ITileDecoderFactory
{
    public List<FakeDecoder> Created { get; } = [];

    public ITileDecoder Create(int slotIndex)
    {
        var decoder = new FakeDecoder(slotIndex);
        Created.Add(decoder);
        return decoder;
    }

    public FakeDecoder ForSlot(int slot) => Created.Single(d => d.Slot == slot);

    public int OpenCount => Created.Count(d => d.IsOpen);
}
