using System.Windows;
using System.Windows.Controls;

namespace EagleEyes.Client.Controls;

/// <summary>Seam for video rendering. See VIDEO_CONTROL_DECISION.md. Placeholder: renders no video.</summary>
public partial class VideoView : UserControl
{
    public static readonly DependencyProperty StreamPathProperty = DependencyProperty.Register(
        nameof(StreamPath), typeof(string), typeof(VideoView),
        new PropertyMetadata(null, (d, e) => ((VideoView)d).Caption.Text = $"No video (placeholder): {e.NewValue}"));

    /// <summary>Media-server path of the stream to show.</summary>
    public string? StreamPath
    {
        get => (string?)GetValue(StreamPathProperty);
        set => SetValue(StreamPathProperty, value);
    }

    public VideoView() => InitializeComponent();
}
