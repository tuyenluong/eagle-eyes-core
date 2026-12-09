using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using EagleEyes.Client.Core.Wall;

namespace EagleEyes.Client.ViewModels;

/// <summary>One tile of the wall: camera name and state text. Updated in place so bindings stay stable.</summary>
public sealed partial class WallTileViewModel : ObservableObject
{
    [ObservableProperty] private string _cameraName = "";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private int _slot;
}

/// <summary>
/// Camera wall page. Maps the camera list from the connection status (fed by ICameraCatalog) into the
/// presenter and polls it on a UI timer. Must be created on the UI thread.
/// </summary>
public sealed partial class CameraWallViewModel : ObservableObject, IDisposable
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(500);

    private readonly CameraWallPresenter _presenter;
    private readonly DispatcherTimer _timer;

    public CameraWallViewModel(ConnectionStatusViewModel status, ITileDecoderFactory decoders)
    {
        Status = status;
        _presenter = new CameraWallPresenter(decoders, TimeProvider.System);
        _presenter.Changed += (_, _) => Sync();
        status.PropertyChanged += OnStatusChanged;
        LoadCameras();

        _timer = new DispatcherTimer { Interval = TickInterval };
        _timer.Tick += (_, _) => _presenter.Tick();
        _timer.Start();
    }

    public ConnectionStatusViewModel Status { get; }
    public ObservableCollection<WallTileViewModel> Tiles { get; } = [];

    [ObservableProperty] private string _pageText = "";
    [ObservableProperty] private int _columns = 3;
    [ObservableProperty] private bool _isFullscreen;

    [RelayCommand] private void SetLayout(string tiles) => _presenter.SetLayout(int.Parse(tiles));
    [RelayCommand] private void NextPage() => _presenter.NextPage();
    [RelayCommand] private void ToggleFullscreen(int slot) => _presenter.ToggleFullscreen(slot);
    [RelayCommand] private void ExitFullscreen() => _presenter.ExitFullscreen();
    [RelayCommand] private void PreviousPage() => _presenter.PreviousPage();

    private void OnStatusChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConnectionStatusViewModel.Cameras))
        {
            LoadCameras();
        }
    }

    private void LoadCameras()
    {
        _presenter.SetCameras(Status.Cameras
            .Where(c => c.Enabled)
            .Select(c => new WallCamera(c.Id, c.DisplayName))
            .ToArray());
        Sync();
    }

    private void Sync()
    {
        var slots = _presenter.Slots;
        while (Tiles.Count > slots.Count) Tiles.RemoveAt(Tiles.Count - 1);
        while (Tiles.Count < slots.Count) Tiles.Add(new WallTileViewModel());
        for (var i = 0; i < slots.Count; i++)
        {
            Tiles[i].Slot = slots[i].Slot;
            Tiles[i].CameraName = slots[i].Label;
            Tiles[i].StateText = slots[i].StateText;
        }
        IsFullscreen = _presenter.IsFullscreen;
        Columns = IsFullscreen ? 1 : _presenter.TileCount switch { 1 => 1, 4 => 2, _ => 3 };
        PageText = $"Page {_presenter.PageIndex + 1} / {_presenter.PageCount}";
    }

    public void Dispose()
    {
        _timer.Stop();
        Status.PropertyChanged -= OnStatusChanged;
        _presenter.Dispose();
    }
}
