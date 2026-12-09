namespace EagleEyes.Client.Core.Wall;

/// <summary>A camera the wall can show: its id and the label shown on its tile.</summary>
public sealed record WallCamera(string Id, string Label);

/// <summary>What one tile slot shows right now. Value equality drives change detection.</summary>
public sealed record WallSlotView(int Slot, string? CameraId, string Label, TileState State)
{
    /// <summary>Short text for the state, for display.</summary>
    public string StateText => State switch
    {
        TileState.Idle => CameraId is null ? "" : "Idle",
        TileState.Connecting => "Connecting",
        TileState.Playing => "Playing",
        TileState.Stalled => "Stalled",
        TileState.Failed => "Failed",
        _ => State.ToString(),
    };
}

/// <summary>
/// UI-agnostic front of <see cref="CameraWall"/>: owns the wall, maps its tiles to per-slot view state and
/// raises <see cref="Changed"/> only when that state differs from the last published one. Not thread-safe;
/// call every member from one thread (the UI thread in the client).
/// </summary>
public sealed class CameraWallPresenter : IDisposable
{
    private readonly CameraWall _wall;
    private Dictionary<string, string> _labels = [];
    private IReadOnlyList<WallSlotView> _slots = [];
    private int _pageIndex;
    private int _pageCount = 1;
    private int? _fullscreenSlot;

    public CameraWallPresenter(ITileDecoderFactory factory, TimeProvider time, TileTimings? timings = null, int layout = 9)
    {
        _wall = new CameraWall(factory, time, timings, layout);
        Refresh();
    }

    /// <summary>Raised after an operation or tick changed the slots, page or fullscreen state.</summary>
    public event EventHandler? Changed;

    /// <summary>One entry per visible slot: all slots of the layout, or just the fullscreen one.</summary>
    public IReadOnlyList<WallSlotView> Slots => _slots;
    public int TileCount => _wall.TileCount;
    public int PageIndex => _pageIndex;
    public int PageCount => _pageCount;
    public int? FullscreenSlot => _fullscreenSlot;
    public bool IsFullscreen => _fullscreenSlot is not null;

    public void SetCameras(IReadOnlyList<WallCamera> cameras)
    {
        ArgumentNullException.ThrowIfNull(cameras);
        _labels = cameras.GroupBy(c => c.Id).ToDictionary(g => g.Key, g => g.First().Label);
        _wall.SetCameras(cameras.Select(c => c.Id).Distinct().ToArray());
        Publish();
    }

    public void SetLayout(int tileCount) { _wall.SetLayout(tileCount); Publish(); }
    public void NextPage() { _wall.NextPage(); Publish(); }
    public void PreviousPage() { _wall.PreviousPage(); Publish(); }

    /// <summary>Shows the slot's camera alone on its main stream. Throws if the slot has no camera.</summary>
    public void EnterFullscreen(int slot) { _wall.EnterFullscreen(slot); Publish(); }

    public void ExitFullscreen() { _wall.ExitFullscreen(); Publish(); }

    /// <summary>
    /// Fullscreen gesture: exits when a slot is fullscreen, otherwise enters on the given slot.
    /// Ignored for an empty or out-of-range slot.
    /// </summary>
    public void ToggleFullscreen(int slot)
    {
        if (_wall.FullscreenTile is not null)
        {
            ExitFullscreen();
        }
        else if (slot >= 0 && slot < _wall.TileCount && _wall.Tiles[slot].CameraId is not null)
        {
            EnterFullscreen(slot);
        }
    }

    /// <summary>Advances stall/timeout/retry rules and publishes if any slot changed.</summary>
    public void Tick() { _wall.Tick(); Publish(); }

    public void Dispose() => _wall.Dispose();

    private void Publish()
    {
        var oldSlots = _slots;
        var oldPage = (_pageIndex, _pageCount, _fullscreenSlot);
        Refresh();
        if (!oldSlots.SequenceEqual(_slots) || oldPage != (_pageIndex, _pageCount, _fullscreenSlot))
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Refresh()
    {
        _pageIndex = _wall.PageIndex;
        _pageCount = _wall.PageCount;
        _fullscreenSlot = _wall.FullscreenTile;
        IEnumerable<WallTile> tiles = _wall.Tiles;
        if (_fullscreenSlot is { } full)
        {
            tiles = tiles.Where(t => t.Index == full);
        }
        _slots = tiles.Select(ToView).ToArray();
    }

    private WallSlotView ToView(WallTile tile)
    {
        var id = tile.CameraId;
        var label = id is not null && _labels.TryGetValue(id, out var l) ? l : id ?? "";
        return new WallSlotView(tile.Index, id, label, tile.State);
    }
}
