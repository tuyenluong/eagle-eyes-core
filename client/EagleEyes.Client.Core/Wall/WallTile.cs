namespace EagleEyes.Client.Core.Wall;

/// <summary>
/// One slot of the wall: a reusable decoder and the state machine that tracks it. Decoder callbacks take the
/// wall's lock, so they never interleave with a view change made on another thread.
/// </summary>
public sealed class WallTile : IDisposable
{
    private readonly ITileDecoder _decoder;
    private readonly Lock _gate;
    private long _lastToken;

    // Token of the open whose callbacks count; 0 (never issued) when nothing is open.
    private long _currentToken;
    private bool _disposed;

    internal WallTile(int index, ITileDecoder decoder, TileStateMachine machine, Lock gate)
    {
        _gate = gate;
        Index = index;
        _decoder = decoder;
        Machine = machine;
        _decoder.FrameDecoded += OnFrameDecoded;
        _decoder.Failed += OnDecoderFailed;
        Machine.StateChanged += OnStateChanged;
    }

    public int Index { get; }
    public TileStateMachine Machine { get; }
    public TileState State => Machine.State;
    public string? CameraId => Machine.CameraId;
    public StreamKind Stream => Machine.Stream;

    /// <summary>Shows a camera on this slot. Does nothing if that camera and stream are already shown.</summary>
    internal void Show(string cameraId, StreamKind kind)
    {
        if (Machine.State != TileState.Idle && Machine.CameraId == cameraId && Machine.Stream == kind)
        {
            return;
        }
        Release();
        ConnectAndOpen(() => Machine.Assign(cameraId, kind), cameraId, kind);
    }

    internal void Release()
    {
        if (Machine.Release())
        {
            CloseDecoder();
        }
    }

    internal void Tick()
    {
        Machine.Tick();
        if (Machine.State == TileState.Failed && Machine.CameraId is { } cameraId)
        {
            ConnectAndOpen(Machine.Retry, cameraId, Machine.Stream);
        }
    }

    // The transition raises StateChanged before the decoder is opened, and a handler may release, close or
    // reassign this tile (or switch layout, or dispose the wall) from there. Open only if the tile is still
    // connecting to this camera and stream, is not disposed, and no nested call has opened the decoder in the
    // meantime; otherwise a decoder would stay open on an Idle tile, or show a different camera than the tile.
    private void ConnectAndOpen(Func<bool> toConnecting, string cameraId, StreamKind kind)
    {
        var lastTokenBefore = Interlocked.Read(ref _lastToken);
        if (!toConnecting())
        {
            return;
        }
        if (!_disposed
            && Machine.State == TileState.Connecting
            && Machine.CameraId == cameraId
            && Machine.Stream == kind
            && Interlocked.Read(ref _lastToken) == lastTokenBefore)
        {
            OpenDecoder(cameraId, kind);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            DisposeLocked();
        }
    }

    private void DisposeLocked()
    {
        _disposed = true;
        _decoder.FrameDecoded -= OnFrameDecoded;
        _decoder.Failed -= OnDecoderFailed;
        Machine.StateChanged -= OnStateChanged;
        CloseDecoder();
        _decoder.Dispose();
    }

    private void OpenDecoder(string cameraId, StreamKind kind)
    {
        var token = Interlocked.Increment(ref _lastToken);
        Interlocked.Exchange(ref _currentToken, token);
        _decoder.Open(cameraId, kind, token);
    }

    private void CloseDecoder()
    {
        Interlocked.Exchange(ref _currentToken, 0);
        _decoder.Close();
    }

    private bool IsCurrent(long token) => token != 0 && Interlocked.Read(ref _currentToken) == token;

    private void OnFrameDecoded(object? sender, TileFrameEventArgs e)
    {
        lock (_gate)
        {
            if (IsCurrent(e.OpenToken))
            {
                Machine.OnFrame();
            }
        }
    }

    private void OnDecoderFailed(object? sender, TileDecoderErrorEventArgs e)
    {
        lock (_gate)
        {
            if (IsCurrent(e.OpenToken))
            {
                Machine.OnError(e.Reason);
            }
        }
    }

    // A failed stream is closed at once so it holds no decoder resources while it waits for its backoff.
    private void OnStateChanged(object? sender, TileStateChangedEventArgs e)
    {
        if (e.NewState == TileState.Failed)
        {
            CloseDecoder();
        }
    }
}
