using EagleEyes.Core.Nvr;

namespace EagleEyes.Core.Tests.Nvr;

/// <summary>In-memory NVR for tests. No network and no files are touched; the fetched path is a made-up name.</summary>
public sealed class FakeNvrAdapter : INvrAdapter
{
    private readonly Dictionary<NvrChannelId, NvrChannel> _channels = [];
    private readonly List<NvrRecording> _recordings = [];

    public SeamVersion Version { get; init; } = new(INvrAdapter.CurrentVersion);

    public IList<NvrDisk> Disks { get; } = [];

    public TimeSpan ClockOffset { get; set; }

    public FakeNvrAdapter AddChannel(string id, string name, bool online = true)
    {
        var channel = new NvrChannelId(id);
        _channels[channel] = new NvrChannel(channel, name, online);
        return this;
    }

    public FakeNvrAdapter AddRecording(string channel, DateTimeOffset from, DateTimeOffset to)
    {
        var id = new NvrChannelId(channel);
        _recordings.Add(new NvrRecording(id, new NvrTimeRange(from, to)));
        return this;
    }

    public Task<IReadOnlyList<NvrChannel>> ListChannelsAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<NvrChannel>>(_channels.Values.OrderBy(c => c.Id.Value, StringComparer.Ordinal).ToList());
    }

    public Task<Uri> GetLiveUriAsync(NvrChannelId channel, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Require(channel);
        return Task.FromResult(new Uri($"rtsp://nvr.invalid/live/{Uri.EscapeDataString(channel.Value)}"));
    }

    public Task<IReadOnlyList<NvrRecording>> FindRecordingsAsync(
        NvrChannelId channel,
        NvrTimeRange range,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Require(channel);
        IReadOnlyList<NvrRecording> found = _recordings
            .Where(r => r.Channel == channel && r.Range.Overlaps(range))
            .OrderBy(r => r.Range.From)
            .ToList();
        return Task.FromResult(found);
    }

    public async Task<NvrFetchedWindow> FetchWindowAsync(
        NvrChannelId channel,
        NvrTimeRange range,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Require(channel);
        var covering = await FindRecordingsAsync(channel, range, cancellationToken);
        if (covering.Count == 0)
        {
            throw new NvrWindowUnavailableException(channel, range);
        }

        var from = covering.Min(r => r.Range.From) is var f && f > range.From ? f : range.From;
        var to = covering.Max(r => r.Range.To) is var t && t < range.To ? t : range.To;
        return new NvrFetchedWindow(channel, new NvrTimeRange(from, to), $"fake/{channel.Value}/{from:yyyyMMddTHHmmss}.mp4");
    }

    public Task<NvrHealth> GetHealthAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new NvrHealth(
            Disks.ToList(),
            _channels.Values.Count(c => c.Online),
            _channels.Count,
            ClockOffset));
    }

    private void Require(NvrChannelId channel)
    {
        if (!_channels.ContainsKey(channel))
        {
            throw new NvrChannelNotFoundException(channel);
        }
    }
}
