using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Core.Tests;

public class OverlayGeometryTests
{
    private const double Eps = 1e-9;

    // 1920x1080 (16:9) in a 800x800 control: letterbox, picture 800x450 at y=175.
    private static OverlayViewport Letterbox(double scale = 1.0) => new(1920, 1080, 800, 800, scale, VideoStretch.Uniform);

    // 1280x720 (16:9) in a 1000x400 control: pillarbox, picture ~711.1x400 at x~144.4.
    private static OverlayViewport Pillarbox(double scale = 1.0) => new(1280, 720, 1000, 400, scale, VideoStretch.Uniform);

    private static void AssertBox(NormalizedBox expected, NormalizedBox? actual, double eps = Eps)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.Left, actual.Value.Left, eps);
        Assert.Equal(expected.Top, actual.Value.Top, eps);
        Assert.Equal(expected.Right, actual.Value.Right, eps);
        Assert.Equal(expected.Bottom, actual.Value.Bottom, eps);
    }

    [Fact]
    public void Letterbox_content_rect_has_bars_above_and_below()
    {
        var content = OverlayGeometry.VideoContentRect(Letterbox());
        Assert.Equal(new OverlayRect(0, 175, 800, 450), content);
    }

    [Fact]
    public void Pillarbox_content_rect_has_bars_left_and_right()
    {
        var content = OverlayGeometry.VideoContentRect(Pillarbox())!.Value;
        Assert.Equal(400 * 16.0 / 9.0, content.Width, Eps);
        Assert.Equal(400, content.Height, Eps);
        Assert.Equal((1000 - content.Width) / 2, content.X, Eps);
        Assert.Equal(0, content.Y, Eps);
    }

    [Fact]
    public void Fill_uses_the_whole_control()
    {
        var vp = new OverlayViewport(1920, 1080, 800, 800, 1.0, VideoStretch.Fill);
        var rect = OverlayGeometry.ToControl(new NormalizedBox(0.25, 0.5, 0.75, 1.0), vp);
        Assert.Equal(new OverlayRect(200, 400, 400, 400), rect);
    }

    [Fact]
    public void Whole_frame_box_maps_to_the_content_rect()
    {
        var vp = Letterbox();
        Assert.Equal(OverlayGeometry.VideoContentRect(vp), OverlayGeometry.ToControl(new NormalizedBox(0, 0, 1, 1), vp));
    }

    public static TheoryData<int, int, double, double, double, string> Viewports() => new()
    {
        { 1920, 1080, 800, 800, 1.0, "letterbox" },
        { 1920, 1080, 800, 800, 1.25, "letterbox" },
        { 1920, 1080, 800, 800, 1.5, "letterbox" },
        { 1920, 1080, 800, 800, 2.0, "letterbox" },
        { 1280, 720, 1000, 400, 1.0, "pillarbox" },
        { 1280, 720, 1000, 400, 1.25, "pillarbox" },
        { 1280, 720, 1000, 400, 1.5, "pillarbox" },
        { 1280, 720, 1000, 400, 2.0, "pillarbox" },
        { 704, 576, 333.3, 211.7, 1.25, "odd sizes" },
    };

    [Theory]
    [MemberData(nameof(Viewports))]
    public void Box_round_trips_normalised_to_control_and_back(int vw, int vh, double cw, double ch, double scale, string _)
    {
        var vp = new OverlayViewport(vw, vh, cw, ch, scale, VideoStretch.Uniform);
        var box = new NormalizedBox(0.123, 0.456, 0.789, 0.987);

        var rect = OverlayGeometry.ToControl(box, vp);

        AssertBox(box, OverlayGeometry.ToNormalized(rect!.Value, vp));
    }

    [Theory]
    [MemberData(nameof(Viewports))]
    public void Point_round_trips_control_to_normalised_and_back(int vw, int vh, double cw, double ch, double scale, string _)
    {
        var vp = new OverlayViewport(vw, vh, cw, ch, scale, VideoStretch.Uniform);
        var content = OverlayGeometry.VideoContentRect(vp)!.Value;
        var point = new OverlayPoint(content.X + (content.Width * 0.3), content.Y + (content.Height * 0.7));

        var n = OverlayGeometry.ToNormalized(point, vp)!.Value;
        var back = OverlayGeometry.ToControl(new NormalizedBox(n.X, n.Y, 1, 1), vp)!.Value;

        Assert.Equal(point.X, back.X, Eps);
        Assert.Equal(point.Y, back.Y, Eps);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Device_pixel_point_round_trips_at_fractional_scale(double scale)
    {
        var vp = Letterbox(scale);
        var box = new NormalizedBox(0.1, 0.2, 0.6, 0.9);

        var device = OverlayGeometry.ToDevicePixels(box, vp)!.Value;
        var dip = OverlayGeometry.ToControl(box, vp)!.Value;
        Assert.Equal(dip.X * scale, device.X, Eps);
        Assert.Equal(dip.Width * scale, device.Width, Eps);

        var topLeft = OverlayGeometry.DevicePixelToNormalized(new OverlayPoint(device.X, device.Y), vp)!.Value;
        Assert.Equal(0.1, topLeft.X, Eps);
        Assert.Equal(0.2, topLeft.Y, Eps);
    }

    [Theory]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void Snapped_edges_land_on_whole_device_pixels_within_half_a_pixel(double scale)
    {
        var vp = Pillarbox(scale);
        var box = new NormalizedBox(0.1234, 0.3333, 0.6789, 0.7777);

        var exact = OverlayGeometry.ToControl(box, vp)!.Value;
        var snapped = OverlayGeometry.ToControl(box, vp, snapToDevicePixels: true)!.Value;

        foreach (var (s, e) in new[] { (snapped.X, exact.X), (snapped.Y, exact.Y), (snapped.Right, exact.Right), (snapped.Bottom, exact.Bottom) })
        {
            Assert.Equal(Math.Round(s * scale), s * scale, 1e-6);
            Assert.True(Math.Abs(s - e) * scale <= 0.5 + 1e-9);
        }
    }

    [Fact]
    public void Dpi_scale_does_not_move_the_box_in_dips()
    {
        var box = new NormalizedBox(0.2, 0.2, 0.4, 0.4);
        Assert.Equal(OverlayGeometry.ToControl(box, Letterbox(1.0)), OverlayGeometry.ToControl(box, Letterbox(1.5)));
    }

    [Theory]
    [InlineData(400, 100)] // top bar
    [InlineData(400, 700)] // bottom bar
    [InlineData(-1, 400)] // outside the control
    public void Point_in_letterbox_bar_is_off_video(double x, double y)
    {
        Assert.Null(OverlayGeometry.ToNormalized(new OverlayPoint(x, y), Letterbox()));
    }

    [Theory]
    [InlineData(50, 200)] // left bar
    [InlineData(950, 200)] // right bar
    public void Point_in_pillarbox_bar_is_off_video(double x, double y)
    {
        Assert.Null(OverlayGeometry.ToNormalized(new OverlayPoint(x, y), Pillarbox()));
    }

    [Fact]
    public void Point_on_the_picture_edge_is_on_video()
    {
        var n = OverlayGeometry.ToNormalized(new OverlayPoint(0, 175), Letterbox());
        Assert.Equal(new NormalizedPoint(0, 0), n);
    }

    [Fact]
    public void Resize_is_a_pure_function_of_the_new_size()
    {
        var box = new NormalizedBox(0.5, 0.5, 1, 1);
        var small = OverlayGeometry.ToControl(box, Letterbox())!.Value;
        var big = OverlayGeometry.ToControl(box, Letterbox() with { ControlWidth = 1600, ControlHeight = 1600 })!.Value;

        Assert.Equal(small.X * 2, big.X, Eps);
        Assert.Equal(small.Y * 2, big.Y, Eps);
        Assert.Equal(small.Width * 2, big.Width, Eps);
    }

    [Theory]
    [InlineData(0, 1080, 800, 800, 1.0)]
    [InlineData(1920, 0, 800, 800, 1.0)]
    [InlineData(1920, 1080, 0, 800, 1.0)]
    [InlineData(1920, 1080, 800, 0, 1.0)]
    [InlineData(1920, 1080, 800, 800, 0)]
    [InlineData(1920, 1080, double.NaN, 800, 1.0)]
    [InlineData(1920, 1080, 800, double.PositiveInfinity, 1.0)]
    public void Degenerate_viewport_maps_nothing(int vw, int vh, double cw, double ch, double scale)
    {
        var vp = new OverlayViewport(vw, vh, cw, ch, scale, VideoStretch.Uniform);

        Assert.Null(OverlayGeometry.VideoContentRect(vp));
        Assert.Null(OverlayGeometry.ToControl(new NormalizedBox(0, 0, 1, 1), vp));
        Assert.Null(OverlayGeometry.ToNormalized(new OverlayPoint(1, 1), vp));
        Assert.Null(OverlayGeometry.DevicePixelToNormalized(new OverlayPoint(1, 1), vp));
    }

    [Fact]
    public void Box_slightly_outside_the_frame_is_clamped()
    {
        AssertBox(new NormalizedBox(0, 0.1, 1, 1), OverlayGeometry.Clamp(new NormalizedBox(-0.001, 0.1, 1.0004, 1.02)));
    }

    [Theory]
    [InlineData(1.1, 0.1, 1.2, 0.2)] // wholly right of the frame
    [InlineData(0.5, 0.5, 0.4, 0.6)] // inverted
    [InlineData(0.5, 0.5, 0.5, 0.6)] // zero width
    [InlineData(double.NaN, 0, 1, 1)]
    public void Box_with_nothing_drawable_is_rejected(double l, double t, double r, double b)
    {
        Assert.Null(OverlayGeometry.Clamp(new NormalizedBox(l, t, r, b)));
        Assert.Null(OverlayGeometry.ToControl(new NormalizedBox(l, t, r, b), Letterbox()));
    }

    [Fact]
    public void Control_rect_overlapping_a_bar_is_cut_to_the_picture()
    {
        // From the top bar into the picture: top edge is clamped to the picture's top.
        var n = OverlayGeometry.ToNormalized(new OverlayRect(200, 100, 200, 200), Letterbox());
        AssertBox(new NormalizedBox(0.25, 0, 0.5, 125.0 / 450), n);
    }

    [Fact]
    public void Control_rect_wholly_in_a_bar_is_off_video()
    {
        Assert.Null(OverlayGeometry.ToNormalized(new OverlayRect(200, 10, 200, 100), Letterbox()));
    }

    // UniformToFill: 1920x1080 in 800x800 -> picture 1422.2x800 at x=-311.1 (left/right cropped).
    private static OverlayViewport CropSides(double scale = 1.0) => new(1920, 1080, 800, 800, scale, VideoStretch.UniformToFill);

    // 1080x1920 in 800x800 -> picture 800x1422.2 at y=-311.1 (top/bottom cropped).
    private static OverlayViewport CropTopBottom(double scale = 1.0) => new(1080, 1920, 800, 800, scale, VideoStretch.UniformToFill);

    [Fact]
    public void UniformToFill_wider_video_is_cropped_left_and_right()
    {
        var c = OverlayGeometry.VideoContentRect(CropSides())!.Value;
        Assert.Equal(800 * 16.0 / 9.0, c.Width, Eps);
        Assert.Equal(800, c.Height, Eps);
        Assert.Equal((800 - c.Width) / 2, c.X, Eps);
        Assert.Equal(0, c.Y, Eps);
        Assert.Equal(new OverlayRect(0, 0, 800, 800), OverlayGeometry.VisibleRect(CropSides()));
    }

    [Fact]
    public void UniformToFill_taller_video_is_cropped_top_and_bottom()
    {
        var c = OverlayGeometry.VideoContentRect(CropTopBottom())!.Value;
        Assert.Equal(800, c.Width, Eps);
        Assert.Equal(800 * 16.0 / 9.0, c.Height, Eps);
        Assert.Equal(0, c.X, Eps);
        Assert.Equal((800 - c.Height) / 2, c.Y, Eps);
    }

    [Fact]
    public void UniformToFill_same_aspect_equals_Uniform_and_Fill()
    {
        var box = new NormalizedBox(0.1, 0.2, 0.6, 0.9);
        var uniform = new OverlayViewport(1600, 900, 800, 450, 1.0, VideoStretch.Uniform);
        var fill = uniform with { Stretch = VideoStretch.Fill };
        var cover = uniform with { Stretch = VideoStretch.UniformToFill };

        var expected = OverlayGeometry.ToControl(box, uniform)!.Value;
        AssertRect(expected, OverlayGeometry.ToControl(box, fill));
        AssertRect(expected, OverlayGeometry.ToControl(box, cover));
        AssertRect(OverlayGeometry.VideoContentRect(uniform)!.Value, OverlayGeometry.VideoContentRect(cover));
    }

    private static void AssertRect(OverlayRect expected, OverlayRect? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected.X, actual.Value.X, Eps);
        Assert.Equal(expected.Y, actual.Value.Y, Eps);
        Assert.Equal(expected.Width, actual.Value.Width, Eps);
        Assert.Equal(expected.Height, actual.Value.Height, Eps);
    }

    [Fact]
    public void UniformToFill_box_fully_in_the_crop_is_not_drawable()
    {
        // Crop is 0..0.21875 of the width on each side.
        Assert.Null(OverlayGeometry.ToControl(new NormalizedBox(0.01, 0.1, 0.2, 0.9), CropSides()));
        Assert.Null(OverlayGeometry.ToControl(new NormalizedBox(0.8, 0.1, 0.99, 0.9), CropSides()));
        Assert.Null(OverlayGeometry.ToControl(new NormalizedBox(0.1, 0.01, 0.9, 0.2), CropTopBottom()));
    }

    [Fact]
    public void UniformToFill_box_straddling_the_crop_edge_is_clipped_to_the_control()
    {
        var c = OverlayGeometry.VideoContentRect(CropSides())!.Value;
        var rect = OverlayGeometry.ToControl(new NormalizedBox(0.1, 0.25, 0.5, 0.75), CropSides())!.Value;
        Assert.Equal(0, rect.X, Eps);
        Assert.Equal(c.X + (0.5 * c.Width), rect.Right, Eps);
        Assert.Equal(200, rect.Y, Eps);
        Assert.Equal(400, rect.Height, Eps);

        var tall = OverlayGeometry.ToControl(new NormalizedBox(0.2, 0.5, 0.4, 0.95), CropTopBottom())!.Value;
        Assert.Equal(800, tall.Bottom, Eps);
        Assert.Equal(160, tall.X, Eps);
    }

    [Fact]
    public void UniformToFill_every_control_point_maps_inside_0_1_and_outside_is_null()
    {
        foreach (var vp in new[] { CropSides(), CropTopBottom() })
        {
            foreach (var (x, y) in new[] { (0.0, 0.0), (800.0, 800.0), (0.0, 800.0), (400.0, 400.0), (1.0, 799.0) })
            {
                var n = OverlayGeometry.ToNormalized(new OverlayPoint(x, y), vp);
                Assert.NotNull(n);
                Assert.InRange(n.Value.X, 0, 1);
                Assert.InRange(n.Value.Y, 0, 1);
            }

            Assert.Equal(new NormalizedPoint(0.5, 0.5), OverlayGeometry.ToNormalized(new OverlayPoint(400, 400), vp));
            Assert.Null(OverlayGeometry.ToNormalized(new OverlayPoint(-1, 400), vp));
            Assert.Null(OverlayGeometry.ToNormalized(new OverlayPoint(400, 801), vp));
        }
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(1.25)]
    [InlineData(1.5)]
    [InlineData(2.0)]
    public void UniformToFill_round_trips_inside_the_visible_region(double scale)
    {
        foreach (var vp in new[] { CropSides(scale), CropTopBottom(scale), new OverlayViewport(704, 576, 333.3, 211.7, scale, VideoStretch.UniformToFill) })
        {
            // Visible box: the centre half of the frame is inside the visible area for these viewports.
            var box = new NormalizedBox(0.4, 0.4, 0.6, 0.6);
            var rect = OverlayGeometry.ToControl(box, vp)!.Value;
            AssertBox(box, OverlayGeometry.ToNormalized(rect, vp));

            var point = new OverlayPoint(vp.ControlWidth * 0.3, vp.ControlHeight * 0.7);
            var n = OverlayGeometry.ToNormalized(point, vp)!.Value;
            var back = OverlayGeometry.ToControl(new NormalizedBox(n.X, n.Y, 1, 1), vp)!.Value;
            Assert.Equal(point.X, back.X, Eps);
            Assert.Equal(point.Y, back.Y, Eps);

            var device = OverlayGeometry.ToDevicePixels(box, vp)!.Value;
            var dn = OverlayGeometry.DevicePixelToNormalized(new OverlayPoint(device.X, device.Y), vp)!.Value;
            Assert.Equal(box.Left, dn.X, Eps);
            Assert.Equal(box.Top, dn.Y, Eps);
        }
    }

    [Fact]
    public void UniformToFill_control_rect_is_cut_to_the_control()
    {
        // Rect hanging off the left edge of the control: only the visible part maps back.
        var c = OverlayGeometry.VideoContentRect(CropSides())!.Value;
        var n = OverlayGeometry.ToNormalized(new OverlayRect(-100, 0, 300, 800), CropSides());
        AssertBox(new NormalizedBox(-c.X / c.Width, 0, (200 - c.X) / c.Width, 1), n);
        Assert.Null(OverlayGeometry.ToNormalized(new OverlayRect(-100, 0, 50, 800), CropSides()));
    }

    [Theory]
    [InlineData(0, 1080, 800, 800, 1.0)]
    [InlineData(1920, 0, 800, 800, 1.0)]
    [InlineData(1920, 1080, 0, 800, 1.0)]
    [InlineData(1920, 1080, 800, 0, 1.0)]
    [InlineData(1920, 1080, 800, 800, 0)]
    [InlineData(1920, 1080, double.NaN, 800, 1.0)]
    [InlineData(1920, 1080, 800, double.PositiveInfinity, 1.0)]
    public void UniformToFill_degenerate_viewport_maps_nothing(int vw, int vh, double cw, double ch, double scale)
    {
        var vp = new OverlayViewport(vw, vh, cw, ch, scale, VideoStretch.UniformToFill);

        Assert.Null(OverlayGeometry.VideoContentRect(vp));
        Assert.Null(OverlayGeometry.VisibleRect(vp));
        Assert.Null(OverlayGeometry.ToControl(new NormalizedBox(0, 0, 1, 1), vp));
        Assert.Null(OverlayGeometry.ToNormalized(new OverlayPoint(1, 1), vp));
        Assert.Null(OverlayGeometry.ToNormalized(new OverlayRect(0, 0, 1, 1), vp));
        Assert.Null(OverlayGeometry.DevicePixelToNormalized(new OverlayPoint(1, 1), vp));
    }
}
