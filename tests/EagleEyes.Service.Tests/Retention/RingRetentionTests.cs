using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Clips;
using EagleEyes.Service.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

/// <summary>Per-camera ring age in the planner and the store, and the lease that keeps retention off a segment under a cut.</summary>
public sealed class RingRetentionTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ring-" + Guid.NewGuid().ToString("N")[..8]);

    public RingRetentionTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private RetentionCandidate Seg(long id, string cam, double minutesAgo, int? ring = null)
    {
        var path = Path.Combine(_root, $"{cam}-{id}.ts");
        File.WriteAllText(path, "x");
        return new(id, cam, path, Now.AddMinutes(-minutesAgo - 1), Now.AddMinutes(-minutesAgo), 10, ring);
    }

    private static readonly VolumeState Roomy = new(1000, 900);
    private static readonly RetentionOptions Global = new() { MaxAgeHours = 24 };

    private static HashSet<long> Planned(IEnumerable<RetentionCandidate> rows, RetentionOptions? o = null, string? root = null) =>
        RetentionPlanner.Plan(rows, Now, Roomy, o ?? Global, root ?? Path.GetTempPath()).Deletions.Select(d => d.Segment.Id).ToHashSet();

    [Fact]
    public void Ring_camera_segments_past_the_ring_age_are_planned_and_younger_ones_kept()
    {
        var rows = new[] { Seg(1, "a", 90, 30), Seg(2, "a", 20, 30), Seg(3, "a", 5, 30) };
        Assert.Equal(new HashSet<long> { 1 }, Planned(rows));
    }

    [Fact]
    public void Camera_without_a_ring_age_behaves_as_before()
    {
        var rows = new[] { Seg(1, "a", 90), Seg(2, "a", 5) };
        Assert.Empty(Planned(rows));
        var old = new[] { Seg(3, "b", 25 * 60), Seg(4, "b", 5) };
        Assert.Equal(new HashSet<long> { 3 }, Planned(old));
    }

    [Fact]
    public void The_global_age_still_caps_a_ring_camera_with_a_longer_ring_age()
    {
        var rows = new[] { Seg(1, "a", 25 * 60, ring: 48 * 60), Seg(2, "a", 5, ring: 48 * 60) };
        Assert.Equal(new HashSet<long> { 1 }, Planned(rows));
    }

    [Fact]
    public void The_newest_segment_of_a_ring_camera_is_never_planned()
    {
        Assert.Empty(Planned([Seg(1, "a", 600, 30)]));
    }

    [Fact]
    public async Task Store_gives_a_ring_age_only_to_hybrid_cameras()
    {
        var options = EagleEyesDb.Options(Path.Combine(_root, "vms.db"));
        await using (var db = new EagleEyesDbContext(options))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.AddRange(
                new Site { SiteId = "s-vms", Name = "s1", CreatedAt = Now },
                new Site { SiteId = "s-hyb", Name = "s2", RecordingMode = RecordingMode.Hybrid, CreatedAt = Now });
            db.Cameras.AddRange(
                new Camera { CameraId = "c-site-hybrid", SiteId = "s-hyb", Name = "a", RingRetentionMinutes = 30, CreatedAt = Now },
                new Camera { CameraId = "c-override-hybrid", SiteId = "s-vms", Name = "b", RingRetentionMinutes = 15, RecordingModeOverride = RecordingMode.Hybrid, CreatedAt = Now },
                new Camera { CameraId = "c-vms", SiteId = "s-vms", Name = "c", RingRetentionMinutes = 10, CreatedAt = Now },
                new Camera { CameraId = "c-override-nvr", SiteId = "s-hyb", Name = "d", RingRetentionMinutes = 10, RecordingModeOverride = RecordingMode.NVR, CreatedAt = Now },
                new Camera { CameraId = "c-hybrid-no-age", SiteId = "s-hyb", Name = "e", CreatedAt = Now });
            foreach (var id in new[] { "c-site-hybrid", "c-override-hybrid", "c-vms", "c-override-nvr", "c-hybrid-no-age" })
            {
                db.RecordingSegments.Add(new RecordingSegment { CameraId = id, Path = "/rec/" + id + ".ts", StartedAt = Now, EndedAt = Now.AddMinutes(1), SizeBytes = 1 });
            }

            await db.SaveChangesAsync(Ct);
        }

        var rows = await new DbRetentionSegmentStore(options).LoadAsync(Ct);
        var byCamera = rows.ToDictionary(r => r.CameraId, r => r.RingMinutes);
        Assert.Equal(30, byCamera["c-site-hybrid"]);
        Assert.Equal(15, byCamera["c-override-hybrid"]);
        Assert.Null(byCamera["c-vms"]);
        Assert.Null(byCamera["c-override-nvr"]);
        Assert.Null(byCamera["c-hybrid-no-age"]);
    }

    private sealed class FakeStore(List<RetentionCandidate> rows) : IRetentionSegmentStore
    {
        public List<RetentionCandidate> Rows { get; } = rows;
        public Task<IReadOnlyList<RetentionCandidate>> LoadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RetentionCandidate>>(Rows.ToList());
        public Task DeleteAsync(long id, CancellationToken ct)
        {
            Rows.RemoveAll(r => r.Id == id);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeVolume : IVolumeInfo
    {
        public VolumeState Read(string directory) => Roomy;
    }

    private RetentionPass Pass(FakeStore store, SegmentLeases leases) =>
        new(store, new FakeVolume(), Options.Create(new RecordingOptionsRoot { OutputRoot = _root }),
            Options.Create(Global), NullLogger<RetentionPass>.Instance, leases);

    [Fact]
    public async Task A_segment_past_its_ring_age_is_kept_while_a_cut_reads_it_and_deleted_after()
    {
        var pastAge = Seg(1, "a", 90, 30);
        var newest = Seg(2, "a", 5, 30);
        var store = new FakeStore([pastAge, newest]);
        var leases = new SegmentLeases();
        var pass = Pass(store, leases);

        var cut = leases.Acquire([pastAge.Path]);
        var during = await pass.RunOnceAsync(Now, Ct);
        Assert.Equal(0, during.DeletedByAge);
        Assert.Equal(1, during.SkippedLeased);
        Assert.True(File.Exists(pastAge.Path));
        Assert.Contains(store.Rows, r => r.Id == 1);

        cut.Dispose();
        var after = await pass.RunOnceAsync(Now, Ct);
        Assert.Equal(1, after.DeletedByAge);
        Assert.False(File.Exists(pastAge.Path));
        Assert.DoesNotContain(store.Rows, r => r.Id == 1);
    }

    [Fact]
    public async Task Two_cuts_on_one_segment_keep_it_until_both_finish()
    {
        var seg = Seg(1, "a", 90, 30);
        var leases = new SegmentLeases();
        var first = leases.Acquire([seg.Path]);
        var second = leases.Acquire([seg.Path]);
        first.Dispose();
        first.Dispose();
        Assert.True(leases.IsLeased(seg.Path));
        second.Dispose();
        Assert.False(leases.IsLeased(seg.Path));
    }

    [Fact]
    public void A_lease_does_not_cover_other_segments_and_blocks_only_its_own_delete()
    {
        var a = Seg(1, "a", 90);
        var b = Seg(2, "a", 80);
        var leases = new SegmentLeases();
        using var cut = leases.Acquire([a.Path]);
        Assert.False(leases.TryDeleteUnleased(a.Path, () => File.Delete(a.Path)));
        Assert.True(leases.TryDeleteUnleased(b.Path, () => File.Delete(b.Path)));
        Assert.True(File.Exists(a.Path));
        Assert.False(File.Exists(b.Path));
    }
}
