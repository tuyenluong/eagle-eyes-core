namespace EagleEyes.Client.Core.Wall;

/// <summary>
/// A grid of tile slots showing one page of cameras. Slots and their decoders are recycled:
/// the factory is called at most once per slot for the life of the wall, and a slot moves to another
/// camera by reopening its decoder. A slot outside the current layout or page is released: its stream
/// is closed and it goes Idle, but its decoder is kept for reuse.
/// <para>
/// Fullscreen shows one tile's camera on the main stream and releases every other tile, so only one
/// stream is decoded while fullscreen. Leaving fullscreen reassigns the current page on the sub stream.
/// </para>
/// <para>
/// Thread-safe: every public member and every decoder callback runs under one re-entrant lock owned by
/// the wall, so a decoder may raise its events on any thread while the UI thread changes the view.
/// State changes are raised while that lock is held, so a handler must not block on another thread that
/// calls into the wall.
/// </para>
/// </summary>
public sealed class CameraWall : IDisposable
{
    /// <summary>The largest layout; also the most decoders the wall will ever create.</summary>
    public const int MaxTiles = 9;

    private static readonly int[] AllowedLayouts = [1, 4, 9];

    private readonly ITileDecoderFactory _factory;
    private readonly TimeProvider _time;
    private readonly TileTimings _timings;
    private readonly WallTile?[] _slots = new WallTile?[MaxTiles];

    // Serializes view changes and decoder callbacks. Re-entrant, so a StateChanged handler on the thread
    // that holds it can change the view again.
    private readonly Lock _gate = new();
    private IReadOnlyList<string> _cameras = [];
    private bool _disposed;

    // Read and written only under _gate. Bumped by every view change. A tile's StateChanged handler can change the view (page, layout,
    // fullscreen, dispose) while an outer Apply is still looping; the outer loop then stops, so it does
    // not undo the newer view with its stale page and layout.
    private int _viewVersion;

    public CameraWall(ITileDecoderFactory factory, TimeProvider time, TileTimings? timings = null, int layout = 9)
    {
        _factory = factory;
        _time = time;
        _timings = timings ?? TileTimings.Default;
        ValidateLayout(layout);
        TileCount = layout;
    }

    public int TileCount { get; private set; }
    public int PageIndex { get; private set; }
    public int PageCount => Math.Max(1, (_cameras.Count + TileCount - 1) / TileCount);

    /// <summary>Index of the fullscreen tile, or null when the grid is shown.</summary>
    public int? FullscreenTile { get; private set; }

    /// <summary>Tiles of the current layout, in grid order.</summary>
    public IReadOnlyList<WallTile> Tiles
    {
        get
        {
            lock (_gate)
            {
                return Enumerable.Range(0, TileCount).Select(GetSlot).ToArray();
            }
        }
    }

    public static bool IsValidLayout(int tileCount) => AllowedLayouts.Contains(tileCount);

    /// <summary>Replaces the camera list and shows its first page.</summary>
    public void SetCameras(IReadOnlyList<string> cameraIds)
    {
        ArgumentNullException.ThrowIfNull(cameraIds);
        lock (_gate)
        {
            _cameras = cameraIds.ToArray();
            PageIndex = 0;
            Apply();
        }
    }

    /// <summary>Changes the grid to 1, 4 or 9 tiles; any other count throws. Keeps the first visible camera on screen.</summary>
    public void SetLayout(int tileCount)
    {
        ValidateLayout(tileCount);
        lock (_gate)
        {
            var firstCamera = PageIndex * TileCount;
            TileCount = tileCount;
            PageIndex = firstCamera / tileCount;
            Apply();
        }
    }

    public void GoToPage(int pageIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(pageIndex, PageCount);
            PageIndex = pageIndex;
            Apply();
        }
    }

    /// <summary>Next page, wrapping to the first.</summary>
    public void NextPage()
    {
        lock (_gate)
        {
            GoToPage((PageIndex + 1) % PageCount);
        }
    }

    /// <summary>Previous page, wrapping to the last.</summary>
    public void PreviousPage()
    {
        lock (_gate)
        {
            GoToPage((PageIndex - 1 + PageCount) % PageCount);
        }
    }

    /// <summary>Shows the tile's camera on its main stream and releases the other tiles.</summary>
    public void EnterFullscreen(int tileIndex)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tileIndex);
        lock (_gate)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(tileIndex, TileCount);
            var target = GetSlot(tileIndex);
            var cameraId = target.CameraId
                ?? throw new InvalidOperationException($"Tile {tileIndex} has no camera to show fullscreen.");

            FullscreenTile = tileIndex;
            var version = ++_viewVersion;
            for (var i = 0; i < TileCount; i++)
            {
                if (i != tileIndex)
                {
                    GetSlot(i).Release();
                    if (version != _viewVersion)
                    {
                        return;
                    }
                }
            }
            target.Show(cameraId, StreamKind.Main);
        }
    }

    /// <summary>Returns to the grid with every tile of the current page on its sub stream.</summary>
    public void ExitFullscreen()
    {
        lock (_gate)
        {
            if (FullscreenTile is null)
            {
                return;
            }
            FullscreenTile = null;
            Apply();
        }
    }

    /// <summary>Applies stall and connect-timeout rules, and retries failed tiles whose backoff has elapsed.</summary>
    public void Tick()
    {
        lock (_gate)
        {
            foreach (var slot in _slots)
            {
                slot?.Tick();
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _viewVersion++;
            foreach (var slot in _slots)
            {
                slot?.Dispose();
            }
        }
    }

    // Callers hold _gate.
    private void Apply()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        FullscreenTile = null;
        var version = ++_viewVersion;
        var first = PageIndex * TileCount;
        for (var i = 0; i < MaxTiles; i++)
        {
            var index = first + i;
            if (i < TileCount && index < _cameras.Count)
            {
                GetSlot(i).Show(_cameras[index], StreamKind.Sub);
            }
            else
            {
                _slots[i]?.Release();
            }
            if (version != _viewVersion)
            {
                return;
            }
        }
    }

    private WallTile GetSlot(int index) =>
        _slots[index] ??= new WallTile(index, _factory.Create(index), new TileStateMachine(_time, _timings), _gate);

    private static void ValidateLayout(int tileCount)
    {
        if (!IsValidLayout(tileCount))
        {
            throw new ArgumentOutOfRangeException(nameof(tileCount), tileCount, "Layout must be 1, 4 or 9 tiles.");
        }
    }
}
