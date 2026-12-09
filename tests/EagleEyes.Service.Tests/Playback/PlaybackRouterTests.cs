using EagleEyes.Core;
using EagleEyes.Core.Nvr;
using EagleEyes.Service.Playback.Routing;

namespace EagleEyes.Service.Tests.Playback;

/// <summary>An in-memory NVR adapter: recordings are given, fetched files are written on demand.</summary>
internal sealed class FakeNvr(string scratch, int bytesPerFetch = 10) : INvrAdapter
{
    public List<NvrRecording> Recordings { get; } = [];
    public int Fetches { get; private set; }
    public SeamVersion Version => new(INvrAdapter.CurrentVersion);

    public Task<IReadOnlyList<NvrChannel>> ListChannelsAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<Uri> GetLiveUriAsync(NvrChannelId channel, CancellationToken ct) => throw new NotSupportedException();
    public Task<NvrHealth> GetHealthAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<NvrRecording>> FindRecordingsAsync(NvrChannelId channel, NvrTimeRange range, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NvrRecording>>(
            Recordings.Where(r => r.Channel == channel && r.Range.Overlaps(range)).OrderBy(r => r.Range.From).ToList());

    public Task<NvrFetchedWindow> FetchWindowAsync(NvrChannelId channel, NvrTimeRange range, CancellationToken ct)
    {
        Fetches++;
        var path = Path.Combine(scratch, $"fetch-{Fetches}.mp4");
        File.WriteAllBytes(path, new byte[bytesPerFetch]);
        return Task.FromResult(new NvrFetchedWindow(channel, range, path));
    }
}

public sealed class PlaybackRouterTests
{
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset M(int minutes) => T0.AddMinutes(minutes);
    private static NvrTimeRange R(int a, int b) => new(M(a), M(b));
    private static readonly NvrChannelId Ch = new("ch1");
    private static IndexedSegment Seg(string p, int a, int b) => new(p, M(a), M(b));
    private static NvrRecording Rec(int a, int b) => new(Ch, R(a, b));

    private static string Show(IReadOnlyList<PlaybackPiece> ps) =>
        string.Join(" ", ps.Select(p => $"{p.Kind}[{(p.Range.From - T0).TotalMinutes}-{(p.Range.To - T0).TotalMinutes}]"));

    [Fact]
    public void Vms_uses_only_our_segments_and_reports_gap()
    {
        var r = PlaybackRouter.Resolve(RecordingMode.VMS, R(0, 30), [Seg("a", 0, 10), Seg("b", 20, 40)], [Rec(0, 30)]);
        Assert.Equal("Segment[0-10] Gap[10-20] Segment[20-30]", Show(r));
        Assert.Equal("b", r[2].SegmentPath);
    }

    [Fact]
    public void Nvr_uses_only_the_nvr_and_ignores_our_segments()
    {
        var r = PlaybackRouter.Resolve(RecordingMode.NVR, R(0, 30), [Seg("a", 0, 30)], [Rec(5, 15)]);
        Assert.Equal("Gap[0-5] Nvr[5-15] Gap[15-30]", Show(r));
    }

    [Fact]
    public void Hybrid_prefers_our_segments_and_fills_the_rest_from_the_nvr_in_time_order()
    {
        var r = PlaybackRouter.Resolve(RecordingMode.Hybrid, R(0, 60), [Seg("a", 10, 20), Seg("b", 40, 50)], [Rec(0, 45)]);
        Assert.Equal("Nvr[0-10] Segment[10-20] Nvr[20-40] Segment[40-50] Gap[50-60]", Show(r));
    }

    [Fact]
    public void Hybrid_reports_gap_where_neither_source_has_footage()
    {
        var r = PlaybackRouter.Resolve(RecordingMode.Hybrid, R(0, 30), [Seg("a", 0, 5)], [Rec(10, 20)]);
        Assert.Equal("Segment[0-5] Gap[5-10] Nvr[10-20] Gap[20-30]", Show(r));
    }

    [Fact]
    public void Segments_are_clipped_to_the_half_open_request()
    {
        var r = PlaybackRouter.Resolve(RecordingMode.VMS, R(10, 20), [Seg("a", 0, 10), Seg("b", 5, 15), Seg("c", 20, 30)], []);
        Assert.Equal("Segment[10-15] Gap[15-20]", Show(r));
    }

    [Fact]
    public void Pieces_cover_the_request_exactly_without_overlap()
    {
        var r = PlaybackRouter.Resolve(RecordingMode.Hybrid, R(0, 100), [Seg("a", 3, 30), Seg("b", 25, 60)], [Rec(0, 40), Rec(35, 80)]);
        Assert.Equal(M(0), r[0].Range.From);
        Assert.Equal(M(100), r[^1].Range.To);
        for (var i = 1; i < r.Count; i++)
        {
            Assert.Equal(r[i - 1].Range.To, r[i].Range.From);
        }
    }

    [Fact]
    public async Task Same_request_shape_routes_a_vms_and_an_nvr_camera_through_the_fake_adapter()
    {
        var scratch = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var nvr = new FakeNvr(scratch);
            nvr.Recordings.Add(Rec(0, 30));
            var request = R(0, 30);
            var recs = await nvr.FindRecordingsAsync(Ch, request, TestContext.Current.CancellationToken);
            var vms = PlaybackRouter.Resolve(RecordingMode.VMS, request, [Seg("a", 0, 30)], recs);
            var viaNvr = PlaybackRouter.Resolve(RecordingMode.NVR, request, [], recs);
            Assert.Equal("Segment[0-30]", Show(vms));
            Assert.Equal("Nvr[0-30]", Show(viaNvr));
        }
        finally
        {
            Directory.Delete(scratch, true);
        }
    }
}

public sealed class NvrWindowCacheTests : IDisposable
{
    private static readonly NvrChannelId Ch = new("ch1");
    private static readonly DateTimeOffset T0 = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory().FullName;
    private string CacheDir => Path.Combine(_root, "cache");
    private static NvrTimeRange W(int i) => new(T0.AddMinutes(i * 10), T0.AddMinutes(i * 10 + 10));

    public void Dispose() => Directory.Delete(_root, true);

    private long BytesOnDisk() => Directory.EnumerateFiles(CacheDir).Sum(f => new FileInfo(f).Length);

    [Fact]
    public async Task Second_request_for_the_same_window_is_a_hit()
    {
        var nvr = new FakeNvr(_root);
        var cache = new NvrWindowCache(nvr, new(CacheDir, 100, TimeSpan.FromMinutes(5)));
        var a = await cache.GetOrFetchAsync(Ch, W(0), TestContext.Current.CancellationToken);
        var b = await cache.GetOrFetchAsync(Ch, W(0), TestContext.Current.CancellationToken);
        Assert.Equal(1, nvr.Fetches);
        Assert.Equal(a.Path, b.Path);
        Assert.StartsWith(CacheDir, a.Path);
    }

    [Fact]
    public async Task At_the_cap_the_oldest_window_is_evicted_and_disk_never_exceeds_the_cap()
    {
        var nvr = new FakeNvr(_root, bytesPerFetch: 10);
        var time = new FakeTime(T0);
        var cache = new NvrWindowCache(nvr, new(CacheDir, 30, TimeSpan.FromHours(1)), time);
        var first = await cache.GetOrFetchAsync(Ch, W(0), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(1));
        await cache.GetOrFetchAsync(Ch, W(1), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromSeconds(1));
        await cache.GetOrFetchAsync(Ch, W(2), TestContext.Current.CancellationToken);
        Assert.Equal(30, cache.TotalBytes);
        Assert.Equal(30, BytesOnDisk());

        time.Advance(TimeSpan.FromSeconds(1));
        await cache.GetOrFetchAsync(Ch, W(3), TestContext.Current.CancellationToken);
        Assert.Equal(30, BytesOnDisk());
        Assert.False(File.Exists(first.Path));
        Assert.Equal(3, Directory.EnumerateFiles(CacheDir).Count());
    }

    [Fact]
    public async Task A_window_larger_than_the_cap_is_refused_and_leaves_nothing_on_disk()
    {
        var nvr = new FakeNvr(_root, bytesPerFetch: 31);
        var cache = new NvrWindowCache(nvr, new(CacheDir, 30, TimeSpan.FromHours(1)));
        await Assert.ThrowsAsync<NvrWindowTooLargeException>(() => cache.GetOrFetchAsync(Ch, W(0), TestContext.Current.CancellationToken));
        Assert.Empty(Directory.EnumerateFiles(CacheDir));
        Assert.Empty(Directory.EnumerateFiles(_root, "fetch-*"));
        Assert.Equal(0, cache.TotalBytes);
    }

    [Fact]
    public async Task Expired_window_is_deleted_and_fetched_again()
    {
        var nvr = new FakeNvr(_root);
        var time = new FakeTime(T0);
        var cache = new NvrWindowCache(nvr, new(CacheDir, 100, TimeSpan.FromMinutes(5)), time);
        var a = await cache.GetOrFetchAsync(Ch, W(0), TestContext.Current.CancellationToken);
        time.Advance(TimeSpan.FromMinutes(5));
        await cache.GetOrFetchAsync(Ch, W(0), TestContext.Current.CancellationToken);
        Assert.Equal(2, nvr.Fetches);
        Assert.Equal(10, BytesOnDisk());
        Assert.True(File.Exists(a.Path));
    }

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public void Advance(TimeSpan by) => _now += by;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
