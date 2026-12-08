using System.Globalization;

namespace EagleEyes.Service.Recording;

/// <summary>A segment file that has finished being written, with the times the index stores.</summary>
/// <param name="Path">The file path as it was given to the detector.</param>
/// <param name="StartedAt">The start instant, read from the file name (UTC).</param>
/// <param name="EndedAt">The next segment's start, or the exit instant for the final file.</param>
public sealed record ClosedSegment(string Path, DateTimeOffset StartedAt, DateTimeOffset EndedAt)
{
    /// <summary>How long the segment ran.</summary>
    public TimeSpan Duration => EndedAt - StartedAt;
}

/// <summary>
/// Decides which segment files of one camera have closed, from file names alone.
/// </summary>
/// <remarks>
/// The start time is the UTC stamp in the name (<see cref="FfmpegRecordingArguments.FileStampPattern"/>),
/// which is what the child process's strftime wrote. FFmpeg's <c>segment_list</c> file is never read:
/// its times are biased. A file is closed once a newer file of the same camera exists; the newest file
/// is still open until the recording process has exited.
/// </remarks>
public static class SegmentCloseDetector
{
    private const string StampFormat = "yyyyMMdd'T'HHmmss'Z'";

    // TryParseExact tolerates shorter fields, so the width is pinned here.
    private const int StampLength = 16;

    /// <summary>Reads the start instant from a segment file name; false for any name that is not a segment stamp.</summary>
    public static bool TryParseStart(string pathOrName, SegmentContainer container, out DateTimeOffset start)
    {
        start = default;
        var name = System.IO.Path.GetFileName(pathOrName);
        var extension = FfmpegRecordingArguments.Extension(container);
        if (!name.EndsWith(extension, StringComparison.Ordinal))
        {
            return false;
        }

        var stamp = name[..^extension.Length];
        return DateTimeOffset.TryParseExact(
            stamp, StampFormat, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out start)
            && stamp.Length == StampLength;
    }

    /// <summary>
    /// The segments that are closed. Names that are not segment stamps are ignored.
    /// </summary>
    /// <param name="files">The files in one camera's folder.</param>
    /// <param name="container">The container, which fixes the extension.</param>
    /// <param name="processExitedAt">
    /// Set once the recording process has exited: the newest file is then closed too, ending at this
    /// instant. A newest file whose end would not be after its start is left out, since it holds nothing.
    /// </param>
    public static IReadOnlyList<ClosedSegment> Detect(
        IEnumerable<string> files, SegmentContainer container, DateTimeOffset? processExitedAt = null)
    {
        var parsed = new List<(string Path, DateTimeOffset Start)>();
        foreach (var file in files)
        {
            if (TryParseStart(file, container, out var start))
            {
                parsed.Add((file, start));
            }
        }

        parsed.Sort((a, b) => a.Start.CompareTo(b.Start));

        var closed = new List<ClosedSegment>();
        for (var i = 0; i < parsed.Count; i++)
        {
            var (path, start) = parsed[i];
            if (i + 1 < parsed.Count)
            {
                // Two files with one stamp cannot be told apart in time; the later one is not a successor.
                if (parsed[i + 1].Start > start)
                {
                    closed.Add(new ClosedSegment(path, start, parsed[i + 1].Start));
                }
            }
            else if (processExitedAt is { } exit && exit > start)
            {
                closed.Add(new ClosedSegment(path, start, exit));
            }
        }

        return closed;
    }
}
