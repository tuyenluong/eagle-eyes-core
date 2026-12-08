using CommunityToolkit.Mvvm.ComponentModel;

namespace EagleEyes.Client.ViewModels;

/// <summary>TODO(card "Playback, overlay and alarm list"): timeline, playback, overlay, alarms. Placeholder only.</summary>
public sealed class PlaybackViewModel(ConnectionStatusViewModel status) : ObservableObject
{
    public ConnectionStatusViewModel Status { get; } = status;
}
