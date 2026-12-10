using System.Diagnostics.Metrics;
using EagleEyes.Service.Clips;
using EagleEyes.Service.Retention;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

/// <summary>The per-camera byte cap on a Hybrid ring: planner, pass, gauge and validator.</summary>
public sealed class RingByteCapTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly VolumeState Roomy = new(100000, 90000);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ringcap-" + Guid.NewGuid().ToString("N")[..8]);

    public RingByteCapTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    // Ten bytes each, minutesAgo apart; ring minutes large so the age rule deletes nothing.
    private RetentionCandidate Seg(long id, string cam, int minutesAgo, int? ring = 600)
    {
        var path = Path.Combine(_root, $"{cam}-{id}.ts");
        File.WriteAllText(path, "x");
        return new(id, cam, path, Now.AddMinutes(-minutesAgo - 1), Now.AddMinutes(-minutesAgo), 10, ring);
    }

    private static RetentionOptions Cap(long? cap) => new() { MaxAgeHours = 24, RingMaxBytesPerCamera = cap };

    private HashSet<long> Planned(IEnumerable<RetentionCandidate> rows, long? cap) =>
        RetentionPlanner.Plan(rows, Now, Roomy, Cap(cap), _root).Deletions.Select(d => d.Segment.Id).ToHashSet();

    [Fact]
    public void Over_the_cap_the_oldest_segments_are_planned_until_the_camera_is_under_it()
    {
        var rows = new[] { Seg(1, "a", 40), Seg(2, "a", 30), Seg(3, "a", 20), Seg(4, "a", 10) };
        var plan = RetentionPlanner.Plan(rows, Now, Roomy, Cap(25), _root);
        Assert.Equal(new long[] { 1, 2 }, plan.Deletions.Select(d => d.Segment.Id));
        Assert.All(plan.Deletions, d => Assert.Equal(RetentionReason.RingCap, d.Reason));
    }

    [Fact]
    public void The_newest_segment_survives_even_when_it_alone_exceeds_the_cap()
    {
        var rows = new[] { Seg(1, "a", 20), Seg(2, "a", 10) };
        Assert.Equal(new HashSet<long> { 1 }, Planned(rows, 5));
    }

    [Fact]
    public void No_cap_or_a_zero_cap_changes_nothing()
    {
        var rows = new[] { Seg(1, "a", 40), Seg(2, "a", 30), Seg(3, "a", 20) };
        Assert.Empty(Planned(rows, null));
        Assert.Empty(Planned(rows, 0));
    }

    [Fact]
    public void A_camera_that_is_not_a_ring_camera_is_untouched_by_the_cap()
    {
        var rows = new[] { Seg(1, "vms", 40, null), Seg(2, "vms", 30, null), Seg(3, "vms", 20, null), Seg(4, "ring", 40), Seg(5, "ring", 10) };
        Assert.Equal(new HashSet<long> { 4 }, Planned(rows, 10));
    }

    [Fact]
    public async Task A_leased_oldest_segment_is_skipped_and_counted_and_the_gauge_reads_the_bytes_still_held()
    {
        var rows = new List<RetentionCandidate> { Seg(1, "a", 40), Seg(2, "a", 30), Seg(3, "a", 20), Seg(4, "a", 10) };
        var leases = new SegmentLeases();
        string leased = rows[0].Path, second = rows[1].Path;
        using var cut = leases.Acquire([leased]);
        using var metrics = new RetentionMetrics();
        var result = await Pass(new FakeStore(rows), leases, metrics, 25).RunOnceAsync(Now, Ct);

        Assert.Equal(1, result.DeletedByRingCap);
        Assert.Equal(1, result.SkippedLeased);
        Assert.True(File.Exists(leased));
        Assert.False(File.Exists(second));
        Assert.Equal(30, ReadGauge(metrics)["a"]); // segments 1, 3 and 4 remain
    }

    [Fact]
    public async Task The_gauge_reads_the_post_cap_bytes()
    {
        var rows = new List<RetentionCandidate> { Seg(1, "a", 40), Seg(2, "a", 30), Seg(3, "a", 20), Seg(4, "a", 10), Seg(5, "v", 10, null) };
        using var metrics = new RetentionMetrics();
        var result = await Pass(new FakeStore(rows), new SegmentLeases(), metrics, 25).RunOnceAsync(Now, Ct);

        Assert.Equal(2, result.DeletedByRingCap);
        var gauge = ReadGauge(metrics);
        Assert.Equal(20, gauge["a"]);
        Assert.False(gauge.ContainsKey("v"));
    }

    [Fact]
    public void The_validator_refuses_a_negative_cap_and_accepts_empty_zero_and_positive()
    {
        Assert.Contains(RetentionOptionsValidator.Problems(new RetentionOptions { RingMaxBytesPerCamera = -1 }), p => p.Contains("RingMaxBytesPerCamera"));
        Assert.Empty(RetentionOptionsValidator.Problems(new RetentionOptions { RingMaxBytesPerCamera = null }));
        Assert.Empty(RetentionOptionsValidator.Problems(new RetentionOptions { RingMaxBytesPerCamera = 0 }));
        Assert.Empty(RetentionOptionsValidator.Problems(new RetentionOptions { RingMaxBytesPerCamera = 1024 }));
    }

    private RetentionPass Pass(FakeStore store, SegmentLeases leases, RetentionMetrics metrics, long cap) =>
        new(store, new FakeVolume(), Options.Create(new RecordingOptionsRoot { OutputRoot = _root }),
            Options.Create(Cap(cap)), NullLogger<RetentionPass>.Instance, leases, metrics);

    private static Dictionary<string, long> ReadGauge(RetentionMetrics metrics)
    {
        var seen = new Dictionary<string, long>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (i.Name == RetentionMetrics.RingBytesName && i.Meter.Name == RetentionMetrics.MeterName) l.EnableMeasurementEvents(i);
        };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
        {
            foreach (var t in tags) if (t.Key == "camera") seen[(string)t.Value!] = value;
        });
        listener.Start();
        listener.RecordObservableInstruments();
        return seen;
    }

    private sealed class FakeStore(List<RetentionCandidate> rows) : IRetentionSegmentStore
    {
        public Task<IReadOnlyList<RetentionCandidate>> LoadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RetentionCandidate>>(rows.ToList());
        public Task DeleteAsync(long id, CancellationToken ct)
        {
            rows.RemoveAll(r => r.Id == id);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeVolume : IVolumeInfo
    {
        public VolumeState Read(string directory) => Roomy;
    }
}
