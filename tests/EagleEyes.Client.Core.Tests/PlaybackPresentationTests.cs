using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Core.Tests;

public class PlaybackPresentationTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly Timebase Tb = Timebase.Rtp90kHz;

    private static RecordedSegment Seg(string id, int startSec, int endSec) =>
        new(id, new TimeRange(T0.AddSeconds(startSec), T0.AddSeconds(endSec)), new RecordingAnchor(T0.AddSeconds(startSec), TimeSpan.Zero));

    [Fact]
    public void Available_text_has_offset() =>
        Assert.Contains("1:05", ClipOpenText.Describe(new ClipOpenResult.Available(Seg("a", 0, 100), TimeSpan.FromSeconds(65))));

    [Theory]
    [InlineData(3725, "1:02:05")]
    [InlineData(5, "0:05")]
    public void Offset_format(double seconds, string expected) =>
        Assert.Equal(expected, ClipOpenText.FormatOffset(TimeSpan.FromSeconds(seconds)));

    [Fact]
    public void Failure_states_have_distinct_text()
    {
        var texts = new[]
        {
            ClipOpenText.Describe(new ClipOpenResult.ClipGone(null)),
            ClipOpenText.Describe(new ClipOpenResult.NoFootage()),
            ClipOpenText.Describe(new ClipOpenResult.UnknownCamera()),
        };
        Assert.Equal(3, texts.Distinct().Count());
        Assert.All(texts, t => Assert.False(string.IsNullOrWhiteSpace(t)));
    }

    [Fact]
    public void Gap_model_gives_fractions_of_window()
    {
        var window = new TimeRange(T0, T0.AddSeconds(100));
        var gaps = TimelineGapModel.Build([Seg("a", 0, 20), Seg("b", 50, 100)], window, TimeSpan.Zero);
        var gap = Assert.Single(gaps);
        Assert.Equal(0.2, gap.StartFraction, 6);
        Assert.Equal(0.3, gap.WidthFraction, 6);
    }

    [Fact]
    public void Gap_model_empty_window_has_no_gaps() =>
        Assert.Empty(TimelineGapModel.Build([], new TimeRange(T0, T0), TimeSpan.Zero));

    private static OverlayViewport Vp(VideoStretch s) => new(1920, 1080, 960, 540, 1.0, s);

    [Fact]
    public void Overlay_drawn_only_for_the_matching_frame()
    {
        long[] frames = [0, 3000, 6000];
        var item = new OverlayItem(new NormalizedBox(0.5, 0.5, 1, 1), Tb.ToTimeSpan(3000), "person");
        var onFrame = OverlayPlacer.Place([item], frames, Tb, 3000, Vp(VideoStretch.Fill));
        var placed = Assert.Single(onFrame);
        Assert.Equal(480, placed.Rect.X, 6);
        Assert.Equal(270, placed.Rect.Y, 6);

        Assert.Empty(OverlayPlacer.Place([item], frames, Tb, 0, Vp(VideoStretch.Fill)));
        Assert.Empty(OverlayPlacer.Place([item], frames, Tb, 6000, Vp(VideoStretch.Fill)));
    }

    [Fact]
    public void Overlay_not_drawn_when_no_frame_is_near_the_event_pts()
    {
        long[] frames = [0, 3000];
        var item = new OverlayItem(new NormalizedBox(0, 0, 1, 1), TimeSpan.FromSeconds(10), "x");
        Assert.Empty(OverlayPlacer.Place([item], frames, Tb, 3000, Vp(VideoStretch.Uniform)));
    }

    [Fact]
    public void Overlay_follows_stretch_mode()
    {
        long[] frames = [0, 3000];
        var item = new OverlayItem(new NormalizedBox(0, 0, 1, 1), TimeSpan.Zero, "x");
        var square = new OverlayViewport(1000, 1000, 800, 400, 1.0, VideoStretch.Uniform);
        var uniform = Assert.Single(OverlayPlacer.Place([item], frames, Tb, 0, square));
        Assert.Equal(400, uniform.Rect.Width, 6);
        Assert.Equal(200, uniform.Rect.X, 6);

        var fill = Assert.Single(OverlayPlacer.Place([item], frames, Tb, 0, square with { Stretch = VideoStretch.Fill }));
        Assert.Equal(800, fill.Rect.Width, 6);

        var cover = Assert.Single(OverlayPlacer.Place([item], frames, Tb, 0, square with { Stretch = VideoStretch.UniformToFill }));
        Assert.Equal(800, cover.Rect.Width, 6);
        Assert.Equal(400, cover.Rect.Height, 6);
    }

    [Fact]
    public void Unusable_viewport_draws_nothing()
    {
        var item = new OverlayItem(new NormalizedBox(0, 0, 1, 1), TimeSpan.Zero, "x");
        Assert.Empty(OverlayPlacer.Place([item], [0], Tb, 0, new OverlayViewport(0, 0, 0, 0, 1, VideoStretch.Fill)));
    }

    [Fact]
    public void Frame_window_sorts_dedupes_and_caps()
    {
        var w = new FramePtsWindow(3);
        foreach (var p in new long[] { 30, 10, 20, 20, 40 })
        {
            w.Add(p);
        }

        Assert.Equal([20L, 30L, 40L], w.Values);
        w.Clear();
        Assert.Empty(w.Values);
    }
}
