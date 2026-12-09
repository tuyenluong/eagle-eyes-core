using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Controls;

/// <summary>
/// Transparent layer placed over a VideoView. Boxes are positioned by OverlayGeometry for the current
/// stretch mode and drawn only when FrameMatcher matches their pts to the shown frame (D16).
/// It never looks at arrival time. No view-model or gRPC types.
/// </summary>
public sealed class OverlayLayer : Canvas
{
    public static readonly DependencyProperty ItemsProperty = Register<IReadOnlyList<OverlayItem>?>(nameof(Items));
    public static readonly DependencyProperty FramePtsProperty = Register<IReadOnlyList<long>?>(nameof(FramePts));
    public static readonly DependencyProperty CurrentFramePtsProperty = Register<long>(nameof(CurrentFramePts));
    public static readonly DependencyProperty VideoPixelWidthProperty = Register<int>(nameof(VideoPixelWidth));
    public static readonly DependencyProperty VideoPixelHeightProperty = Register<int>(nameof(VideoPixelHeight));
    public static readonly DependencyProperty StretchModeProperty = Register<VideoStretch>(nameof(StretchMode));

    public OverlayLayer()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        SizeChanged += (_, _) => Redraw();
    }

    public IReadOnlyList<OverlayItem>? Items { get => (IReadOnlyList<OverlayItem>?)GetValue(ItemsProperty); set => SetValue(ItemsProperty, value); }
    public IReadOnlyList<long>? FramePts { get => (IReadOnlyList<long>?)GetValue(FramePtsProperty); set => SetValue(FramePtsProperty, value); }
    public long CurrentFramePts { get => (long)GetValue(CurrentFramePtsProperty); set => SetValue(CurrentFramePtsProperty, value); }
    public int VideoPixelWidth { get => (int)GetValue(VideoPixelWidthProperty); set => SetValue(VideoPixelWidthProperty, value); }
    public int VideoPixelHeight { get => (int)GetValue(VideoPixelHeightProperty); set => SetValue(VideoPixelHeightProperty, value); }
    public VideoStretch StretchMode { get => (VideoStretch)GetValue(StretchModeProperty); set => SetValue(StretchModeProperty, value); }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi) => Redraw();

    private static DependencyProperty Register<T>(string name) =>
        DependencyProperty.Register(name, typeof(T), typeof(OverlayLayer),
            new PropertyMetadata(default(T), (d, _) => ((OverlayLayer)d).Redraw()));

    private void Redraw()
    {
        Children.Clear();
        if (Items is not { Count: > 0 } items || FramePts is null)
        {
            return;
        }

        var viewport = new OverlayViewport(VideoPixelWidth, VideoPixelHeight, ActualWidth, ActualHeight,
            VisualTreeHelper.GetDpi(this).DpiScaleX, StretchMode);
        foreach (var placed in OverlayPlacer.Place(items, FramePts, Timebase.Rtp90kHz, CurrentFramePts, viewport))
        {
            var box = new Rectangle
            {
                Width = placed.Rect.Width,
                Height = placed.Rect.Height,
                Stroke = Brushes.OrangeRed,
                StrokeThickness = 2,
                ToolTip = placed.Item.Label,
            };
            SetLeft(box, placed.Rect.X);
            SetTop(box, placed.Rect.Y);
            Children.Add(box);
        }
    }
}
