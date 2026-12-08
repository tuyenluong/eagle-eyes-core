using CommunityToolkit.Mvvm.ComponentModel;

namespace EagleEyes.Client.ViewModels;

/// <summary>TODO(card "Camera wall"): tiles, layout, per-camera video. Placeholder only.</summary>
public sealed class CameraWallViewModel(ConnectionStatusViewModel status) : ObservableObject
{
    public ConnectionStatusViewModel Status { get; } = status;
}
