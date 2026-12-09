using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Recording;

/// <summary>Options bound from the "Recording" section: how the recorder (seam S4) runs FFmpeg.</summary>
/// <remarks>
/// No credential lives here. The recorder reads from MediaMTX (D4), which allows reading without
/// credentials; the camera credentials stay with MediaMTX's own pull.
/// </remarks>
public sealed class RecordingOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Recording";

    /// <summary>
    /// Whether the host records the enabled cameras from start to stop. Off by default, because
    /// <see cref="OutputRoot"/> has no default and the rest of the host must still start without it.
    /// </summary>
    /// <remarks>
    /// Read without options validation (see <c>AddRecorder</c>): the validator refuses an empty
    /// <see cref="OutputRoot"/>, which is the normal state while this is false.
    /// </remarks>
    public bool Enabled { get; set; }

    /// <summary>The FFmpeg executable: a bare name resolved on PATH, or a full path.</summary>
    public string FfmpegPath { get; set; } = "ffmpeg";

    /// <summary>
    /// The ffprobe executable used to count the frames of each closed segment: a bare name resolved on
    /// PATH, or a full path. When it cannot be run, segments are indexed without a frame count.
    /// </summary>
    public string FfprobePath { get; set; } = "ffprobe";

    /// <summary>The absolute directory that holds one sub-directory of segment files per camera.</summary>
    public string OutputRoot { get; set; } = "";

    /// <summary>
    /// The length of each segment file in seconds. Must be a whole positive multiple of the 2 s
    /// keyframe interval, because the segmenter can only cut at a keyframe.
    /// </summary>
    public int SegmentSeconds { get; set; } = 60;

    /// <summary>
    /// The RTSP base URL of MediaMTX. A camera is read from <c>{MediaServerRtspBaseUrl}/{StreamPath}</c>,
    /// the path the reconciler creates for it. Must not carry user-info.
    /// </summary>
    public string MediaServerRtspBaseUrl { get; set; } = "rtsp://127.0.0.1:8554/";

    /// <summary>
    /// The RTSP socket I/O timeout in seconds. FFmpeg exits when the source is silent this long, so the
    /// outage is logged and the recorder restarts it. Must be positive.
    /// </summary>
    public int RtspTimeoutSeconds { get; set; } = 10;

    /// <summary>The segment length as a time span.</summary>
    public TimeSpan SegmentLength => TimeSpan.FromSeconds(SegmentSeconds);

    /// <summary>The MediaMTX URL of a stream path.</summary>
    /// <param name="streamPath">The MediaMTX path name of the camera.</param>
    /// <returns>The absolute RTSP URL.</returns>
    public string SourceUrl(string streamPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamPath);
        return MediaServerRtspBaseUrl.TrimEnd('/') + "/" + streamPath.Trim().TrimStart('/');
    }
}

/// <summary>Refuses recording options that would make every FFmpeg start fail or write to the wrong place.</summary>
public sealed class RecordingOptionsValidator : IValidateOptions<RecordingOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, RecordingOptions options)
    {
        var problems = Problems(options);
        return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
    }

    /// <summary>Lists what is wrong with the options, in words an operator can act on.</summary>
    /// <param name="options">The options.</param>
    /// <returns>The problems; empty when the options are valid.</returns>
    public static IReadOnlyList<string> Problems(RecordingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var problems = new List<string>();

        if (string.IsNullOrWhiteSpace(options.FfmpegPath))
        {
            problems.Add($"{RecordingOptions.SectionName}:FfmpegPath is empty.");
        }

        if (string.IsNullOrWhiteSpace(options.OutputRoot) || !Path.IsPathFullyQualified(options.OutputRoot))
        {
            problems.Add($"{RecordingOptions.SectionName}:OutputRoot must be an absolute path.");
        }

        var keyframeSeconds = (int)FfmpegRecordingArguments.KeyframeInterval.TotalSeconds;
        if (options.SegmentSeconds <= 0 || options.SegmentSeconds % keyframeSeconds != 0)
        {
            problems.Add(
                $"{RecordingOptions.SectionName}:SegmentSeconds is {options.SegmentSeconds}; it must be a positive multiple of the {keyframeSeconds} s keyframe interval.");
        }

        if (options.RtspTimeoutSeconds <= 0)
        {
            problems.Add($"{RecordingOptions.SectionName}:RtspTimeoutSeconds is {options.RtspTimeoutSeconds}; it must be positive.");
        }

        if (!Uri.TryCreate(options.MediaServerRtspBaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("rtsp" or "rtsps"))
        {
            problems.Add($"{RecordingOptions.SectionName}:MediaServerRtspBaseUrl must be an absolute rtsp:// or rtsps:// URL.");
        }
        else if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            problems.Add($"{RecordingOptions.SectionName}:MediaServerRtspBaseUrl must not carry credentials.");
        }

        return problems;
    }
}
