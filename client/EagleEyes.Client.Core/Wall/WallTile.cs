namespace EagleEyes.Client.Core.Wall;

/// <summary>One slot of the wall: a reusable decoder and the state machine that tracks it.</summary>
public sealed class WallTile : IDisposable
{
    private readonly ITileDecoder _decoder;
    private long _lastToken;

    // Token of the open whose callbacks count; 0 (never issued) when nothing is open.
    private long _currentToken;

    internal WallTile(int index, ITileDecoder decoder, TileStateMachine machine)
    {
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
        Machine.Assign(cameraId, kind);
        OpenDecoder(cameraId, kind);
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
        if (Machine.State == TileState.Failed && Machine.CameraId is { } cameraId && Machine.Retry())
        {
            OpenDecoder(cameraId, Machine.Stream);
        }
    }

    public void Dispose()
    {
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
        if (IsCurrent(e.OpenToken))
        {
            Machine.OnFrame();
        }
    }

    private void OnDecoderFailed(object? sender, TileDecoderErrorEventArgs e)
    {
        if (IsCurrent(e.OpenToken))
        {
            Machine.OnError(e.Reason);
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
