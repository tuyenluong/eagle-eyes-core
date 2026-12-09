using System.Globalization;
using EagleEyes.Core;

namespace EagleEyes.Service.Recording;

/// <summary>The container each segment file is written in.</summary>
public enum SegmentContainer
{
    /// <summary>MPEG transport stream, <c>.ts</c>.</summary>
    MpegTs,

    /// <summary>MP4, <c>.mp4</c>.</summary>
    Mp4,
}

/// <summary>What one camera's recording process needs to know.</summary>
/// <param name="Camera">The camera. Its id names the camera's directory under <paramref name="OutputDirectory"/>.</param>
/// <param name="RtspUrl">The camera stream, <c>rtsp</c> or <c>rtsps</c>.</param>
/// <param name="OutputDirectory">The absolute directory that holds one sub-directory per camera.</param>
public sealed record FfmpegRecordingOptions(CameraId Camera, string RtspUrl, string OutputDirectory)
{
    /// <summary>The target length of each segment file. Default 60 s.</summary>
    public TimeSpan SegmentLength { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The segment container. The clip-cut spike only ever wrote mp4 and did not compare containers;
    /// MPEG-TS is the default because a crash leaves the last file readable up to its last whole
    /// 188-byte packet, while an mp4 cut off before its trailer has no index and cannot be read at all.
    /// </summary>
    public SegmentContainer Container { get; init; } = SegmentContainer.MpegTs;

    /// <summary>
    /// How long a socket read or connect may block before FFmpeg gives up and exits. Without it a
    /// source that goes silent can leave FFmpeg hanging with nothing logged. Default 10 s.
    /// </summary>
    public TimeSpan RtspTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Builds the FFmpeg argument list that records one camera into fixed-length segment files.</summary>
/// <remarks>
/// The result is a list with one entry per argument, never a joined command line, so a URL with
/// spaces or <c>&amp;</c> reaches FFmpeg as a single argument. Each file is named with the UTC time
/// FFmpeg opened it, which is the segment's wall-clock start; the name is only UTC when the child runs
/// with <see cref="ChildEnvironment"/>.
/// </remarks>
public static class FfmpegRecordingArguments
{
    /// <summary>The keyframe interval the segment length must be a whole multiple of.</summary>
    /// <remarks>
    /// The segmenter can only cut at a keyframe, and with <c>-c copy</c> FFmpeg cannot place one: the
    /// 2 s interval is a setting on the camera's encoder and has to be configured there.
    /// </remarks>
    public static readonly TimeSpan KeyframeInterval = TimeSpan.FromSeconds(2);

    /// <summary>The strftime pattern of a segment file name, without its extension.</summary>
    public const string FileStampPattern = "%Y%m%dT%H%M%SZ";

    /// <summary>
    /// The environment the child must run with. FFmpeg expands <c>-strftime</c> in the child's local
    /// time zone, so without <c>TZ=UTC0</c> the <c>Z</c> in every file name would be false.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ChildEnvironment { get; } =
        new Dictionary<string, string> { ["TZ"] = "UTC0" };

    private static readonly string[] Global = ["-hide_banner", "-nostdin", "-loglevel", "error"];

    /// <summary>The full argument list: global options, the RTSP input and the segment output.</summary>
    /// <param name="options">The camera's recording options.</param>
    /// <returns>One entry per argument.</returns>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public static IReadOnlyList<string> Build(FfmpegRecordingOptions options) =>
        Build(options, InputArguments(options));

    /// <summary>The full argument list with a caller-supplied input part in place of the RTSP input.</summary>
    /// <param name="options">The camera's recording options.</param>
    /// <param name="input">The input arguments, ending in <c>-i</c> and its source.</param>
    /// <returns>One entry per argument.</returns>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public static IReadOnlyList<string> Build(FfmpegRecordingOptions options, IReadOnlyList<string> input)
    {
        ArgumentNullException.ThrowIfNull(input);
        var output = OutputArguments(options);
        return [.. Global, .. input, .. output];
    }

    /// <summary>The RTSP input part: TCP transport, then the camera URL as one argument.</summary>
    /// <param name="options">The camera's recording options.</param>
    /// <returns>One entry per argument.</returns>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public static IReadOnlyList<string> InputArguments(FfmpegRecordingOptions options)
    {
        Validate(options);
        // The RTSP demuxer's -timeout is the socket I/O timeout in microseconds (FFmpeg 8.1.2:
        // "set timeout (in microseconds) of socket I/O operations"); -stimeout is not listed.
        var micros = options.RtspTimeout.Ticks / (TimeSpan.TicksPerMillisecond / 1000);
        return ["-rtsp_transport", "tcp", "-timeout", micros.ToString(CultureInfo.InvariantCulture), "-i", options.RtspUrl];
    }

    /// <summary>The output part: stream copy into the segment muxer, ending in the file name pattern.</summary>
    /// <param name="options">The camera's recording options.</param>
    /// <returns>One entry per argument.</returns>
    /// <exception cref="ArgumentException">The options are not valid.</exception>
    public static IReadOnlyList<string> OutputArguments(FfmpegRecordingOptions options)
    {
        Validate(options);
        var seconds = (long)options.SegmentLength.TotalSeconds;
        return
        [
            // Video only: the spike measured video, and audio is not recorded.
            "-map", "0:v:0",
            "-c", "copy",
            "-f", "segment",
            "-segment_format", FormatName(options.Container),
            "-segment_time", seconds.ToString(CultureInfo.InvariantCulture),
            "-reset_timestamps", "1",
            "-strftime", "1",
            SegmentPathPattern(options),
        ];
    }

    /// <summary>The directory the camera's segment files are written to.</summary>
    /// <param name="options">The camera's recording options.</param>
    /// <returns>The directory path.</returns>
    public static string CameraDirectory(FfmpegRecordingOptions options)
    {
        Validate(options);
        return Path.Combine(options.OutputDirectory, options.Camera.Value);
    }

    /// <summary>The file extension of a container, with its dot.</summary>
    /// <param name="container">The container.</param>
    /// <returns>The extension.</returns>
    public static string Extension(SegmentContainer container) => container switch
    {
        SegmentContainer.MpegTs => ".ts",
        SegmentContainer.Mp4 => ".mp4",
        _ => throw new ArgumentOutOfRangeException(nameof(container), container, "Unknown segment container."),
    };

    private static string FormatName(SegmentContainer container) => container switch
    {
        SegmentContainer.MpegTs => "mpegts",
        SegmentContainer.Mp4 => "mp4",
        _ => throw new ArgumentOutOfRangeException(nameof(container), container, "Unknown segment container."),
    };

    private static string SegmentPathPattern(FfmpegRecordingOptions options)
    {
        // With -strftime 1 the whole path goes through strftime, so a literal % must be doubled.
        var directory = CameraDirectory(options).Replace("%", "%%", StringComparison.Ordinal);
        return Path.Combine(directory, FileStampPattern + Extension(options.Container));
    }

    private static void Validate(FfmpegRecordingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var id = options.Camera.Value
            ?? throw new ArgumentException("The camera id is missing.", nameof(options));
        if (id is "." or ".." || id.IndexOfAny(['/', '\\']) >= 0 || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"The camera id '{id}' cannot be used as a directory name.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.RtspUrl))
        {
            throw new ArgumentException("The camera URL is empty.", nameof(options));
        }

        if (!Uri.TryCreate(options.RtspUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != "rtsp" && uri.Scheme != "rtsps"))
        {
            throw new ArgumentException("The camera URL must be an absolute rtsp:// or rtsps:// URL.", nameof(options));
        }

        if (string.IsNullOrWhiteSpace(options.OutputDirectory) || !Path.IsPathFullyQualified(options.OutputDirectory))
        {
            throw new ArgumentException("The output directory must be an absolute path.", nameof(options));
        }

        var length = options.SegmentLength;
        if (length <= TimeSpan.Zero
            || length.Ticks % TimeSpan.TicksPerSecond != 0
            || length.Ticks % KeyframeInterval.Ticks != 0)
        {
            throw new ArgumentException(
                $"The segment length {length} must be a positive whole number of seconds and a multiple of the {KeyframeInterval.TotalSeconds} s keyframe interval.",
                nameof(options));
        }

        if (options.RtspTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentException("The RTSP timeout must be positive.", nameof(options));
        }

        _ = FormatName(options.Container);
    }
}
