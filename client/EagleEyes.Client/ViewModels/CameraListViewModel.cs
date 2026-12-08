using CommunityToolkit.Mvvm.ComponentModel;

namespace EagleEyes.Client.ViewModels;

/// <summary>Camera list page. Data comes from the shared connection status (last known list).</summary>
public sealed class CameraListViewModel(ConnectionStatusViewModel status) : ObservableObject
{
    public ConnectionStatusViewModel Status { get; } = status;
}
