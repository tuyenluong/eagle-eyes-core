namespace EagleEyes.Client.Core.Playback;

/// <summary>Operator-readable text for the outcome of opening the clip behind an alarm.</summary>
public static class ClipOpenText
{
    public static string Describe(ClipOpenResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result switch
        {
            ClipOpenResult.Available a => $"Clip ready, starting {FormatOffset(a.SeekOffset)} into the recording.",
            ClipOpenResult.ClipGone => "The recording file is no longer available (removed or lost).",
            ClipOpenResult.NoFootage => "No footage was recorded for this camera at that time.",
            ClipOpenResult.UnknownCamera => "This camera is not known to the server.",
            _ => "The clip could not be opened.",
        };
    }

    /// <summary>h:mm:ss, or m:ss under an hour, with whole seconds.</summary>
    public static string FormatOffset(TimeSpan offset)
    {
        var whole = TimeSpan.FromSeconds(Math.Floor(offset.TotalSeconds));
        return whole.TotalHours >= 1 ? whole.ToString(@"h\:mm\:ss") : whole.ToString(@"m\:ss");
    }
}

/// <summary>A gap on the timeline as fractions (0-1) of the visible window, for the view to scale.</summary>
public sealed record TimelineGapSpan(TimeRange Range, double StartFraction, double WidthFraction);

/// <summary>Gaps model for the playback timeline, built from <see cref="TimelineCoverage"/>.</summary>
public static class TimelineGapModel
{
    public static IReadOnlyList<TimelineGapSpan> Build(IEnumerable<RecordedSegment> segments, TimeRange window, TimeSpan joinTolerance)
    {
        ArgumentNullException.ThrowIfNull(segments);
        if (window.End <= window.Start)
        {
            return [];
        }

        var total = window.Duration.TotalSeconds;
        return TimelineCoverage.Gaps(segments.Select(s => s.Range), window, joinTolerance)
            .Select(g => new TimelineGapSpan(
                g,
                (g.Start - window.Start).TotalSeconds / total,
                g.Duration.TotalSeconds / total))
            .ToList();
    }
}

/// <summary>An overlay candidate: a box and the event pts it belongs to.</summary>
public sealed record OverlayItem(NormalizedBox Box, TimeSpan EventPts, string Label);

/// <summary>An overlay ready to draw, in control DIPs.</summary>
public sealed record PlacedOverlay(OverlayItem Item, OverlayRect Rect);

/// <summary>
/// Chooses which overlays to draw for the frame on screen. Matching is by frame timestamp
/// (D16, <see cref="FrameMatcher"/>): an item is drawn only when it matches the displayed frame's pts.
/// Arrival time is never an input.
/// </summary>
public static class OverlayPlacer
{
    public static IReadOnlyList<PlacedOverlay> Place(
        IEnumerable<OverlayItem> items,
        IReadOnlyList<long> framePts,
        Timebase timebase,
        long currentFramePts,
        OverlayViewport viewport,
        bool snapToDevicePixels = true)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(framePts);
        var placed = new List<PlacedOverlay>();
        if (!viewport.IsUsable)
        {
            return placed;
        }

        foreach (var item in items)
        {
            if (FrameMatcher.Match(framePts, timebase, item.EventPts) is not { } match || match.FramePts != currentFramePts)
            {
                continue;
            }

            if (OverlayGeometry.ToControl(item.Box, viewport, snapToDevicePixels) is { } rect)
            {
                placed.Add(new PlacedOverlay(item, rect));
            }
        }

        return placed;
    }
}

/// <summary>The most recent presented frame timestamps, sorted and bounded, as input to <see cref="FrameMatcher"/>.</summary>
public sealed class FramePtsWindow(int capacity = 256)
{
    private readonly List<long> _pts = [];

    public IReadOnlyList<long> Values => _pts;

    /// <summary>Records a presented frame; duplicates are ignored and the oldest is dropped past capacity.</summary>
    public void Add(long pts)
    {
        var i = _pts.BinarySearch(pts);
        if (i >= 0)
        {
            return;
        }

        _pts.Insert(~i, pts);
        if (_pts.Count > capacity)
        {
            _pts.RemoveAt(0);
        }
    }

    public void Clear() => _pts.Clear();
}
