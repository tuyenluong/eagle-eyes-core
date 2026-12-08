using CommunityToolkit.Mvvm.ComponentModel;
using EagleEyes.Client.Models;
using EagleEyes.Client.Services;

namespace EagleEyes.Client.ViewModels;

/// <summary>Bindable connection state, shared by every window. Must be created on the UI thread.</summary>
public sealed partial class ConnectionStatusViewModel : ObservableObject
{
    private readonly SynchronizationContext _ui = SynchronizationContext.Current
        ?? throw new InvalidOperationException("Create on the UI thread.");

    [ObservableProperty] private ConnectionState _state;
    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string? _lastError;
    [ObservableProperty] private IReadOnlyList<CameraInfo> _cameras = [];

    public ConnectionStatusViewModel(IConnectionMonitor monitor)
    {
        Apply(monitor.Current);
        monitor.Changed += s => _ui.Post(_ => Apply(s), null);
    }

    private void Apply(ConnectionSnapshot s)
    {
        State = s.State;
        LastError = s.LastError;
        Cameras = s.Cameras;
        StatusText = s.State switch
        {
            ConnectionState.Connecting => "Connecting to backend...",
            ConnectionState.Connected => "Connected",
            ConnectionState.Reconnecting => $"Connection lost. Reconnecting (attempt {s.FailedAttempts})...",
            _ => $"Backend unreachable. Retrying (attempt {s.FailedAttempts})...",
        };
    }
}
