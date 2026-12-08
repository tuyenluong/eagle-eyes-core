using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace EagleEyes.Client.ViewModels;

/// <summary>Navigation host. CurrentPage is rendered through DataTemplates keyed by view-model type.</summary>
public sealed partial class ShellViewModel : ObservableObject
{
    private readonly CameraListViewModel _cameras;
    private readonly CameraWallViewModel _wall;
    private readonly PlaybackViewModel _playback;

    [ObservableProperty] private object _currentPage;

    public ConnectionStatusViewModel Status { get; }

    public ShellViewModel(ConnectionStatusViewModel status, CameraListViewModel cameras,
        CameraWallViewModel wall, PlaybackViewModel playback)
    {
        Status = status;
        _cameras = cameras;
        _wall = wall;
        _playback = playback;
        _currentPage = cameras;
    }

    [RelayCommand] private void ShowCameras() => CurrentPage = _cameras;
    [RelayCommand] private void ShowWall() => CurrentPage = _wall;
    [RelayCommand] private void ShowPlayback() => CurrentPage = _playback;
}
