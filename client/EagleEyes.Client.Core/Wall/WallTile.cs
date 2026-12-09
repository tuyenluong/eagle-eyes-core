namespace EagleEyes.Client.Core.Wall;

/// <summary>One slot of the wall: a reusable decoder and the state machine that tracks it.</summary>
public sealed class WallTile : IDisposable
{
    private readonly ITileDecoder _decoder;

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
        _decoder.Open(cameraId, kind);
    }

    internal void Release()
    {
        if (Machine.Release())
        {
            _decoder.Close();
        }
    }

    internal void Tick()
    {
        Machine.Tick();
        if (Machine.State == TileState.Failed && Machine.CameraId is { } cameraId && Machine.Retry())
        {
            _decoder.Open(cameraId, Machine.Stream);
        }
    }

    public void Dispose()
    {
        _decoder.FrameDecoded -= OnFrameDecoded;
        _decoder.Failed -= OnDecoderFailed;
        Machine.StateChanged -= OnStateChanged;
        _decoder.Close();
        _decoder.Dispose();
    }

    private void OnFrameDecoded(object? sender, EventArgs e) => Machine.OnFrame();

    private void OnDecoderFailed(object? sender, TileDecoderErrorEventArgs e) => Machine.OnError(e.Reason);

    // A failed stream is closed at once so it holds no decoder resources while it waits for its backoff.
    private void OnStateChanged(object? sender, TileStateChangedEventArgs e)
    {
        if (e.NewState == TileState.Failed)
        {
            _decoder.Close();
        }
    }
}
