using System.Globalization;

namespace EagleEyes.Service.Recording;

/// <summary>A segment file that has finished being written, with the times the index stores.</summary>
/// <param name="Path">The file path as it was given to the detector.</param>
/// <param name="StartedAt">The start instant (UTC): the file name's stamp, refined by the file's creation time when known.</param>
/// <param name="EndedAt">The next segment's start, or the exit instant for the final file.</param>
public sealed record ClosedSegment(string Path, DateTimeOffset StartedAt, DateTimeOffset EndedAt)
{
    /// <summary>How long the segment ran.</summary>
    public TimeSpan Duration => EndedAt - StartedAt;
}

/// <summary>
/// Decides which segment files of one camera have closed, from file names and, optionally, creation times.
/// </summary>
/// <remarks>
/// The start time is the UTC stamp in the name (<see cref="FfmpegRecordingArguments.FileStampPattern"/>),
/// which is what the child process's strftime wrote, refined to sub-second by the file's creation time
/// when that agrees with the stamp (<see cref="RefineStart"/>). FFmpeg's <c>segment_list</c> file is never read:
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

    /// <summary>How far before the name stamp a creation time may lie and still be taken as the open instant.</summary>
    public static readonly TimeSpan CreationSlack = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// The start to store for a file whose name stamp is <paramref name="stamp"/> (whole seconds):
    /// the file's creation time when it agrees with the stamp, that is lies in
    /// [stamp - <see cref="CreationSlack"/>, stamp + 1 s + <see cref="CreationSlack"/>); otherwise the stamp.
    /// </summary>
    /// <remarks>
    /// The segment muxer creates the file and formats its strftime name at the same instant, so the
    /// creation time is that wall-clock instant at sub-second resolution. A creation time outside the
    /// window means a copied or touched file, or a file system without a birth time.
    /// </remarks>
    public static DateTimeOffset RefineStart(DateTimeOffset stamp, DateTimeOffset? createdAt)
    {
        if (createdAt is { } created
            && created >= stamp - CreationSlack
            && created < stamp + TimeSpan.FromSeconds(1) + CreationSlack)
        {
            return created.ToUniversalTime();
        }

        return stamp;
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
    /// <param name="creationTimeOf">
    /// Reads a file's creation time (UTC), or null when it is unknown. When given, each start is refined
    /// by <see cref="RefineStart"/> and a segment ends at the refined start of the next one. Null keeps
    /// the whole-second name stamps. A refinement that would end a segment at or before its start is
    /// dropped for the name stamps.
    /// </param>
    public static IReadOnlyList<ClosedSegment> Detect(
        IEnumerable<string> files,
        SegmentContainer container,
        DateTimeOffset? processExitedAt = null,
        Func<string, DateTimeOffset?>? creationTimeOf = null)
    {
        var parsed = new List<(string Path, DateTimeOffset Stamp)>();
        foreach (var file in files)
        {
            if (TryParseStart(file, container, out var start))
            {
                parsed.Add((file, start));
            }
        }

        parsed.Sort((a, b) => a.Stamp.CompareTo(b.Stamp));

        var refined = new DateTimeOffset[parsed.Count];
        for (var i = 0; i < parsed.Count; i++)
        {
            refined[i] = creationTimeOf is null
                ? parsed[i].Stamp
                : RefineStart(parsed[i].Stamp, creationTimeOf(parsed[i].Path));
        }

        var closed = new List<ClosedSegment>();
        for (var i = 0; i < parsed.Count; i++)
        {
            var (path, stamp) = parsed[i];
            if (i + 1 < parsed.Count)
            {
                // Two files with one stamp cannot be told apart in time; the later one is not a successor.
                if (parsed[i + 1].Stamp > stamp)
                {
                    closed.Add(refined[i + 1] > refined[i]
                        ? new ClosedSegment(path, refined[i], refined[i + 1])
                        : new ClosedSegment(path, stamp, parsed[i + 1].Stamp));
                }
            }
            else if (processExitedAt is { } exit)
            {
                if (exit > refined[i])
                {
                    closed.Add(new ClosedSegment(path, refined[i], exit));
                }
                else if (exit > stamp)
                {
                    closed.Add(new ClosedSegment(path, stamp, exit));
                }
            }
        }

        return closed;
    }
}
