using EagleEyes.Core;
using EagleEyes.Core.Nvr;

namespace EagleEyes.Service.Playback.Routing;

/// <summary>Where a piece of a playback range comes from.</summary>
public enum PlaybackSourceKind
{
    /// <summary>One of our own closed segments.</summary>
    Segment,
    /// <summary>Footage the NVR holds, to be fetched through the NVR adapter.</summary>
    Nvr,
    /// <summary>Nothing recorded by any source that applies.</summary>
    Gap,
}

/// <summary>One time-ordered piece of a routed range.</summary>
/// <param name="Kind">Source of the piece.</param>
/// <param name="Range">The part of the request this piece covers, half-open UTC.</param>
/// <param name="SegmentPath">Path of our segment file for <see cref="PlaybackSourceKind.Segment"/>; otherwise null.</param>
public sealed record PlaybackPiece(PlaybackSourceKind Kind, NvrTimeRange Range, string? SegmentPath = null);

/// <summary>A closed segment of our own index, reduced to what routing needs.</summary>
/// <param name="Path">The segment file.</param>
/// <param name="Start">Start, inclusive.</param>
/// <param name="End">End, exclusive.</param>
public sealed record IndexedSegment(string Path, DateTimeOffset Start, DateTimeOffset End);

/// <summary>
/// Resolves a time range to ordered source pieces. Pure: it takes the effective mode, the segments
/// and the NVR recordings already looked up, and does no I/O.
/// </summary>
/// <remarks>
/// PROPOSAL: in Hybrid, our own segments win wherever they exist and the NVR only fills the time
/// we do not have. Rationale: ours are local and need no fetch. Reversing the preference is a
/// one-line change here. The pieces are disjoint, ascending, and together cover the request exactly.
/// </remarks>
public static class PlaybackRouter
{
    /// <summary>Routes a request.</summary>
    /// <param name="mode">The camera's effective recording mode.</param>
    /// <param name="request">The requested range.</param>
    /// <param name="segments">Our closed segments for the camera (any order, may overlap the request edges).</param>
    /// <param name="nvrRecordings">The NVR's recordings overlapping the request (ignored in VMS mode).</param>
    /// <returns>Ordered pieces, gaps included.</returns>
    public static IReadOnlyList<PlaybackPiece> Resolve(
        RecordingMode mode,
        NvrTimeRange request,
        IReadOnlyList<IndexedSegment> segments,
        IReadOnlyList<NvrRecording> nvrRecordings)
    {
        var pieces = new List<PlaybackPiece>();

        if (mode != RecordingMode.NVR)
        {
            foreach (var (start, end, seg) in Spans(segments.Select(s => (s.Start, s.End, (string?)s.Path)), request))
            {
                pieces.Add(new PlaybackPiece(PlaybackSourceKind.Segment, new NvrTimeRange(start, end), seg));
            }
        }

        if (mode != RecordingMode.VMS)
        {
            var nvr = Spans(nvrRecordings.Select(r => (r.Range.From, r.Range.To, (string?)null)), request).ToList();
            foreach (var hole in Holes(request, pieces))
            {
                foreach (var (start, end, _) in nvr)
                {
                    var s = start > hole.From ? start : hole.From;
                    var e = end < hole.To ? end : hole.To;
                    if (s < e)
                    {
                        pieces.Add(new PlaybackPiece(PlaybackSourceKind.Nvr, new NvrTimeRange(s, e)));
                    }
                }
            }
        }

        foreach (var hole in Holes(request, pieces))
        {
            pieces.Add(new PlaybackPiece(PlaybackSourceKind.Gap, hole));
        }

        return pieces.OrderBy(p => p.Range.From).ToList();
    }

    // Clips spans to the request, sorts them, and trims overlap so each span starts at or after the previous end.
    private static IEnumerable<(DateTimeOffset Start, DateTimeOffset End, string? Tag)> Spans(
        IEnumerable<(DateTimeOffset Start, DateTimeOffset End, string? Tag)> input, NvrTimeRange request)
    {
        var cursor = request.From;
        foreach (var (rawStart, rawEnd, tag) in input.OrderBy(i => i.Start))
        {
            var start = rawStart.ToUniversalTime();
            var end = rawEnd.ToUniversalTime();
            if (start < cursor)
            {
                start = cursor;
            }

            if (end > request.To)
            {
                end = request.To;
            }

            if (start < end)
            {
                yield return (start, end, tag);
                cursor = end;
            }
        }
    }

    private static List<NvrTimeRange> Holes(NvrTimeRange request, List<PlaybackPiece> covered)
    {
        var holes = new List<NvrTimeRange>();
        var cursor = request.From;
        foreach (var p in covered.Where(p => p.Kind != PlaybackSourceKind.Gap).OrderBy(p => p.Range.From))
        {
            if (p.Range.From > cursor)
            {
                holes.Add(new NvrTimeRange(cursor, p.Range.From));
            }

            if (p.Range.To > cursor)
            {
                cursor = p.Range.To;
            }
        }

        if (cursor < request.To)
        {
            holes.Add(new NvrTimeRange(cursor, request.To));
        }

        return holes;
    }
}
