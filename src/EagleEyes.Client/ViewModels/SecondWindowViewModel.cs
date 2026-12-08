namespace EagleEyes.Client.ViewModels;

/// <summary>View model of the second window: shared connection status plus its own wall page.</summary>
public sealed class SecondWindowViewModel(ConnectionStatusViewModel status, CameraWallViewModel wall)
{
    public ConnectionStatusViewModel Status { get; } = status;
    public CameraWallViewModel Wall { get; } = wall;
}
