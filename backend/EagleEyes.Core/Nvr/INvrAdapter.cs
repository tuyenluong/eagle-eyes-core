namespace EagleEyes.Core.Nvr;

/// <summary>
/// The NVR Adapter: the one layer that talks to a site's existing NVR (D20). It is used only for
/// cameras whose Recording Mode is NVR or Hybrid (D4).
/// </summary>
/// <remarks>
/// The method set follows the NVR Adapter note. The record shapes are a proposal: the note names the
/// operations and says <see cref="FetchWindowAsync"/> yields a local fMP4 file made with
/// <c>-c copy</c>, and nothing more. The default implementation is ONVIF (Profile S for live,
/// Profile G for search and replay); how much of Profile G an NVR supports depends on model and
/// firmware, so an implementation must say "not supported" rather than return an empty answer.
/// The client never talks to the NVR (D12): footage reaches it through VMS Service.
/// </remarks>
public interface INvrAdapter : ISeam
{
    /// <summary>The version of this seam contract that this build speaks.</summary>
    public const int CurrentVersion = 1;

    /// <summary>Lists the channels the NVR has, so they can be mapped to cameras.</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>Every channel, whether it is online or not.</returns>
    Task<IReadOnlyList<NvrChannel>> ListChannelsAsync(CancellationToken cancellationToken);

    /// <summary>Gets the RTSP URI MediaMTX pulls for a channel.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The live RTSP URI.</returns>
    /// <exception cref="NvrChannelNotFoundException">The NVR has no such channel.</exception>
    Task<Uri> GetLiveUriAsync(NvrChannelId channel, CancellationToken cancellationToken);

    /// <summary>Searches the NVR's recordings of a channel that overlap a time range.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="range">The time range, in UTC.</param>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The recordings that overlap the range, oldest first. Empty when there are none.</returns>
    /// <exception cref="NvrChannelNotFoundException">The NVR has no such channel.</exception>
    Task<IReadOnlyList<NvrRecording>> FindRecordingsAsync(
        NvrChannelId channel,
        NvrTimeRange range,
        CancellationToken cancellationToken);

    /// <summary>
    /// Fetches a time window of a channel into a local fMP4 file, copied without re-encoding, so the
    /// playback router can serve it like one of our own segments.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <param name="range">The window to fetch, in UTC.</param>
    /// <param name="cancellationToken">Cancels the call and abandons the fetch.</param>
    /// <returns>The fetched window.</returns>
    /// <exception cref="NvrChannelNotFoundException">The NVR has no such channel.</exception>
    /// <exception cref="NvrWindowUnavailableException">The NVR has nothing recorded in the window.</exception>
    Task<NvrFetchedWindow> FetchWindowAsync(
        NvrChannelId channel,
        NvrTimeRange range,
        CancellationToken cancellationToken);

    /// <summary>Reports disks, channels online and the clock offset to the VMS PC (D16).</summary>
    /// <param name="cancellationToken">Cancels the call.</param>
    /// <returns>The NVR's health right now.</returns>
    Task<NvrHealth> GetHealthAsync(CancellationToken cancellationToken);
}

/// <summary>Identifier of a channel on the NVR, as the NVR names it (for example an ONVIF profile token).</summary>
public readonly record struct NvrChannelId
{
    /// <summary>Creates a channel id from a non-empty string.</summary>
    /// <exception cref="ArgumentException">The value is null, empty or whitespace.</exception>
    public NvrChannelId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value.Trim();
    }

    /// <summary>The trimmed id. Compared case-sensitively, because the NVR owns the spelling.</summary>
    public string Value { get; }

    /// <inheritdoc />
    public override string ToString() => Value;
}

/// <summary>A half-open UTC time range, <c>[From, To)</c>.</summary>
public readonly record struct NvrTimeRange
{
    /// <summary>Creates a range.</summary>
    /// <exception cref="ArgumentException">An end is not UTC (non-zero offset).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="to"/> is not after <paramref name="from"/>.</exception>
    public NvrTimeRange(DateTimeOffset from, DateTimeOffset to)
    {
        if (from.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The range must be in UTC.", nameof(from));
        }

        if (to.Offset != TimeSpan.Zero)
        {
            throw new ArgumentException("The range must be in UTC.", nameof(to));
        }

        if (to <= from)
        {
            throw new ArgumentOutOfRangeException(nameof(to), to, "The end of the range must be after its start.");
        }

        From = from;
        To = to;
    }

    /// <summary>Start, inclusive.</summary>
    public DateTimeOffset From { get; }

    /// <summary>End, exclusive.</summary>
    public DateTimeOffset To { get; }

    /// <summary>Length of the range.</summary>
    public TimeSpan Duration => To - From;

    /// <summary>True when the two ranges share any time.</summary>
    /// <param name="other">The other range.</param>
    /// <returns>Whether they overlap.</returns>
    public bool Overlaps(NvrTimeRange other) => From < other.To && other.From < To;
}

/// <summary>One channel on the NVR.</summary>
/// <param name="Id">The NVR's id for the channel.</param>
/// <param name="Name">The name set on the NVR, for display.</param>
/// <param name="Online">True while the NVR is receiving video from the channel.</param>
public sealed record NvrChannel(NvrChannelId Id, string Name, bool Online);

/// <summary>One recorded span on the NVR.</summary>
/// <param name="Channel">The channel.</param>
/// <param name="Range">When it was recorded.</param>
public sealed record NvrRecording(NvrChannelId Channel, NvrTimeRange Range);

/// <summary>A window fetched from the NVR into a local file.</summary>
/// <param name="Channel">The channel.</param>
/// <param name="Range">The window actually covered, which can be narrower than asked for.</param>
/// <param name="Path">The local fMP4 file.</param>
public sealed record NvrFetchedWindow(NvrChannelId Channel, NvrTimeRange Range, string Path);

/// <summary>State of one NVR disk.</summary>
/// <param name="Name">The disk's name on the NVR.</param>
/// <param name="Healthy">False when the NVR reports a fault.</param>
/// <param name="CapacityBytes">Total size.</param>
/// <param name="FreeBytes">Free space.</param>
public sealed record NvrDisk(string Name, bool Healthy, long CapacityBytes, long FreeBytes);

/// <summary>NVR health, for Observability.</summary>
/// <param name="Disks">Every disk.</param>
/// <param name="ChannelsOnline">Channels that are online.</param>
/// <param name="ChannelsTotal">All channels.</param>
/// <param name="ClockOffset">NVR clock minus VMS PC clock; positive means the NVR is ahead.</param>
public sealed record NvrHealth(
    IReadOnlyList<NvrDisk> Disks,
    int ChannelsOnline,
    int ChannelsTotal,
    TimeSpan ClockOffset);

/// <summary>Thrown when a call names a channel the NVR does not have.</summary>
public sealed class NvrChannelNotFoundException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="channel">The unknown channel.</param>
    public NvrChannelNotFoundException(NvrChannelId channel)
        : base($"The NVR has no channel '{channel}'.")
    {
        Channel = channel;
    }

    /// <summary>The unknown channel.</summary>
    public NvrChannelId Channel { get; }
}

/// <summary>Thrown when the NVR has nothing recorded in a requested window.</summary>
public sealed class NvrWindowUnavailableException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="channel">The channel.</param>
    /// <param name="range">The window asked for.</param>
    public NvrWindowUnavailableException(NvrChannelId channel, NvrTimeRange range)
        : base($"The NVR has no recording of channel '{channel}' between {range.From:O} and {range.To:O}.")
    {
        Channel = channel;
        Range = range;
    }

    /// <summary>The channel.</summary>
    public NvrChannelId Channel { get; }

    /// <summary>The window asked for.</summary>
    public NvrTimeRange Range { get; }
}
