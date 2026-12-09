namespace EagleEyes.Client.Core.Playback;

/// <summary>Axis-aligned box in normalised 0-1 video space (D8), matching the contract's <c>BoundingBox</c> fields.</summary>
public readonly record struct NormalizedBox(double Left, double Top, double Right, double Bottom)
{
    public double Width => Right - Left;
    public double Height => Bottom - Top;
}

/// <summary>Point in normalised 0-1 video space (D8).</summary>
public readonly record struct NormalizedPoint(double X, double Y);

/// <summary>Point in control space. Units are whatever the caller's rect uses: DIPs or device pixels.</summary>
public readonly record struct OverlayPoint(double X, double Y);

/// <summary>Rectangle in control space.</summary>
public readonly record struct OverlayRect(double X, double Y, double Width, double Height)
{
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>How the video is fitted into its control.</summary>
public enum VideoStretch
{
    /// <summary>Keep the aspect ratio and centre the picture; the rest is letterbox or pillarbox bars.</summary>
    Uniform,

    /// <summary>Stretch the picture to the whole control, distorting the aspect ratio.</summary>
    Fill,
}

/// <summary>
/// Everything the overlay mapping depends on. The mapping is a pure function of this value, so a
/// resize or a DPI change is handled by building a new viewport, never by mutating state.
/// </summary>
/// <param name="VideoPixelWidth">Native width of the decoded frame in pixels. Pixels are assumed square.</param>
/// <param name="VideoPixelHeight">Native height of the decoded frame in pixels.</param>
/// <param name="ControlWidth">Width of the video control in device-independent units.</param>
/// <param name="ControlHeight">Height of the video control in device-independent units.</param>
/// <param name="DpiScale">Device pixels per device-independent unit, for example 1.25 at 120 DPI.</param>
/// <param name="Stretch">How the video fills the control.</param>
public readonly record struct OverlayViewport(
    int VideoPixelWidth,
    int VideoPixelHeight,
    double ControlWidth,
    double ControlHeight,
    double DpiScale,
    VideoStretch Stretch)
{
    /// <summary>True when every size is positive and finite, so a mapping exists.</summary>
    public bool IsUsable =>
        VideoPixelWidth > 0 && VideoPixelHeight > 0 &&
        double.IsFinite(ControlWidth) && ControlWidth > 0 &&
        double.IsFinite(ControlHeight) && ControlHeight > 0 &&
        double.IsFinite(DpiScale) && DpiScale > 0;
}

/// <summary>
/// The one place overlay geometry crosses between normalised 0-1 video space and control space.
/// All control-space results are in device-independent units unless a method says device pixels.
/// Every method returns null instead of throwing when the viewport is degenerate (a zero-sized
/// control during layout, or no frame decoded yet), because that is a normal state, not a bug.
/// </summary>
public static class OverlayGeometry
{
    /// <summary>The rectangle, in DIPs, that the video picture occupies inside the control.</summary>
    public static OverlayRect? VideoContentRect(OverlayViewport viewport)
    {
        if (!viewport.IsUsable)
        {
            return null;
        }

        if (viewport.Stretch == VideoStretch.Fill)
        {
            return new OverlayRect(0, 0, viewport.ControlWidth, viewport.ControlHeight);
        }

        var videoAspect = viewport.VideoPixelWidth / (double)viewport.VideoPixelHeight;
        var controlAspect = viewport.ControlWidth / viewport.ControlHeight;

        if (videoAspect > controlAspect)
        {
            // Video is wider than the control: full width, bars above and below (letterbox).
            var height = viewport.ControlWidth / videoAspect;
            return new OverlayRect(0, (viewport.ControlHeight - height) / 2, viewport.ControlWidth, height);
        }

        // Video is narrower or equal: full height, bars left and right (pillarbox).
        var width = viewport.ControlHeight * videoAspect;
        return new OverlayRect((viewport.ControlWidth - width) / 2, 0, width, viewport.ControlHeight);
    }

    /// <summary>
    /// Clamps a box that is slightly outside 0-1 back into range. Returns null when a coordinate is
    /// not a number, the box is inverted, or nothing with positive area is left inside the frame.
    /// </summary>
    public static NormalizedBox? Clamp(NormalizedBox box)
    {
        if (!double.IsFinite(box.Left) || !double.IsFinite(box.Top) ||
            !double.IsFinite(box.Right) || !double.IsFinite(box.Bottom))
        {
            return null;
        }

        var clamped = new NormalizedBox(
            Math.Clamp(box.Left, 0, 1),
            Math.Clamp(box.Top, 0, 1),
            Math.Clamp(box.Right, 0, 1),
            Math.Clamp(box.Bottom, 0, 1));

        return clamped.Width > 0 && clamped.Height > 0 ? clamped : null;
    }

    /// <summary>
    /// Maps a normalised box to a DIP rectangle in the control. With
    /// <paramref name="snapToDevicePixels"/> each edge lands on a whole device pixel, so the stroke
    /// is crisp at fractional DPI scales.
    /// </summary>
    public static OverlayRect? ToControl(NormalizedBox box, OverlayViewport viewport, bool snapToDevicePixels = false)
    {
        if (VideoContentRect(viewport) is not { } content || Clamp(box) is not { } b)
        {
            return null;
        }

        var left = content.X + (b.Left * content.Width);
        var top = content.Y + (b.Top * content.Height);
        var right = content.X + (b.Right * content.Width);
        var bottom = content.Y + (b.Bottom * content.Height);

        if (snapToDevicePixels)
        {
            left = Snap(left, viewport.DpiScale);
            top = Snap(top, viewport.DpiScale);
            right = Snap(right, viewport.DpiScale);
            bottom = Snap(bottom, viewport.DpiScale);
        }

        return new OverlayRect(left, top, right - left, bottom - top);
    }

    /// <summary>Maps a normalised box to a rectangle in device pixels of the control.</summary>
    public static OverlayRect? ToDevicePixels(NormalizedBox box, OverlayViewport viewport) =>
        ToControl(box, viewport) is { } dip ? Scale(dip, viewport.DpiScale) : null;

    /// <summary>
    /// Maps a DIP point in the control to normalised video space. Returns null when the point is in
    /// the letterbox or pillarbox bars or outside the control, so a click there selects nothing.
    /// </summary>
    public static NormalizedPoint? ToNormalized(OverlayPoint controlPoint, OverlayViewport viewport)
    {
        if (VideoContentRect(viewport) is not { } content ||
            !double.IsFinite(controlPoint.X) || !double.IsFinite(controlPoint.Y))
        {
            return null;
        }

        if (controlPoint.X < content.X || controlPoint.X > content.Right ||
            controlPoint.Y < content.Y || controlPoint.Y > content.Bottom)
        {
            return null;
        }

        return new NormalizedPoint(
            Math.Clamp((controlPoint.X - content.X) / content.Width, 0, 1),
            Math.Clamp((controlPoint.Y - content.Y) / content.Height, 0, 1));
    }

    /// <summary>Same as <see cref="ToNormalized(OverlayPoint, OverlayViewport)"/> for a point in device pixels.</summary>
    public static NormalizedPoint? DevicePixelToNormalized(OverlayPoint devicePoint, OverlayViewport viewport) =>
        viewport.IsUsable
            ? ToNormalized(new OverlayPoint(devicePoint.X / viewport.DpiScale, devicePoint.Y / viewport.DpiScale), viewport)
            : null;

    /// <summary>
    /// Maps a DIP rectangle drawn in the control (for example a zone dragged by the user) back to
    /// normalised space. The part over the bars is cut off; null when nothing lies on the picture.
    /// </summary>
    public static NormalizedBox? ToNormalized(OverlayRect controlRect, OverlayViewport viewport)
    {
        if (VideoContentRect(viewport) is not { } content)
        {
            return null;
        }

        return Clamp(new NormalizedBox(
            (controlRect.X - content.X) / content.Width,
            (controlRect.Y - content.Y) / content.Height,
            (controlRect.Right - content.X) / content.Width,
            (controlRect.Bottom - content.Y) / content.Height));
    }

    private static double Snap(double dip, double scale) => Math.Round(dip * scale, MidpointRounding.AwayFromZero) / scale;

    private static OverlayRect Scale(OverlayRect r, double scale) =>
        new(r.X * scale, r.Y * scale, r.Width * scale, r.Height * scale);
}
