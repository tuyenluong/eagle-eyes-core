using EagleEyes.Service.Retention;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests.Retention;

public sealed class RetentionPassTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 9, 0, 0, 0, TimeSpan.Zero);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "retention-" + Guid.NewGuid().ToString("N"));
    private readonly string _outside = Path.Combine(Path.GetTempPath(), "retention-out-" + Guid.NewGuid().ToString("N"));

    public RetentionPassTests()
    {
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(_outside);
    }

    public void Dispose()
    {
        Directory.Delete(_root, true);
        Directory.Delete(_outside, true);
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

    private sealed class FakeVolume(VolumeState state) : IVolumeInfo
    {
        public VolumeState Read(string directory) => state;
    }

    private RetentionCandidate Seg(long id, string cam, double hoursAgo, long size = 10, bool create = true, string? dir = null)
    {
        var path = Path.Combine(dir ?? _root, $"{cam}-{id}.ts");
        if (create) File.WriteAllText(path, "x");
        return new(id, cam, path, Now.AddHours(-hoursAgo - 0.01), Now.AddHours(-hoursAgo), size);
    }

    private RetentionPass Pass(FakeStore store, VolumeState vol, RetentionOptions? o = null) =>
        new(store, new FakeVolume(vol), Options.Create(new RecordingOptionsRoot { OutputRoot = _root }),
            Options.Create(o ?? new RetentionOptions { MaxAgeHours = 24 }), NullLogger<RetentionPass>.Instance);

    private static VolumeState Roomy => new(1000, 900);

    [Fact]
    public async Task Age_deletion_removes_file_and_row_and_keeps_newest()
    {
        var old = Seg(1, "a", 48);
        var newest = Seg(2, "a", 30);
        var store = new FakeStore([old, newest]);
        var r = await Pass(store, Roomy).RunOnceAsync(Now, TestContext.Current.CancellationToken);
        Assert.Equal(1, r.DeletedByAge);
        Assert.False(File.Exists(old.Path));
        Assert.True(File.Exists(newest.Path));
        Assert.Equal([2L], store.Rows.Select(x => x.Id));
    }

    [Fact]
    public async Task Volume_deletion_stops_at_target()
    {
        // used 950/1000; each segment frees 100; low water 80% needs two deletions.
        var rows = new List<RetentionCandidate> { Seg(1, "a", 5, 100), Seg(2, "a", 4, 100), Seg(3, "a", 3, 100), Seg(4, "a", 2, 100) };
        var store = new FakeStore(rows);
        var r = await Pass(store, new(1000, 50)).RunOnceAsync(Now, TestContext.Current.CancellationToken);
        Assert.Equal(2, r.DeletedByVolume);
        Assert.True(r.VolumeTargetReached);
        Assert.Equal([3L, 4L], store.Rows.Select(x => x.Id));
    }

    [Fact]
    public async Task Missing_file_row_is_healed()
    {
        var gone = Seg(1, "a", 1, create: false);
        var keep = Seg(2, "a", 0.5);
        var store = new FakeStore([gone, keep]);
        var r = await Pass(store, Roomy).RunOnceAsync(Now, TestContext.Current.CancellationToken);
        Assert.Equal(1, r.RowsHealed);
        Assert.Equal([2L], store.Rows.Select(x => x.Id));
    }

    [Fact]
    public async Task Failed_file_delete_keeps_row_and_continues()
    {
        // A read-only directory makes File.Delete throw UnauthorizedAccess. Unix only.
        if (OperatingSystem.IsWindows()) return;
        var locked = Path.Combine(_root, "locked");
        Directory.CreateDirectory(locked);
        var bad = Seg(1, "a", 72, dir: locked);
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var good = Seg(2, "a", 60);
        var newest = Seg(3, "a", 1);
        var store = new FakeStore([bad, good, newest]);
        var r = await Pass(store, Roomy).RunOnceAsync(Now, TestContext.Current.CancellationToken);
        Assert.Equal(1, r.Failures);
        Assert.Equal(1, r.DeletedByAge);
        Assert.Equal([1L, 3L], store.Rows.Select(x => x.Id).Order());
        File.SetUnixFileMode(locked, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    [Fact]
    public async Task File_outside_root_is_never_touched()
    {
        var outside = Seg(1, "a", 100, dir: _outside);
        var newest = Seg(2, "a", 1);
        var store = new FakeStore([outside, newest]);
        await Pass(store, new(1000, 10)).RunOnceAsync(Now, TestContext.Current.CancellationToken);
        Assert.True(File.Exists(outside.Path));
        Assert.Equal(2, store.Rows.Count);
    }

    [Fact]
    public async Task Disabled_hosted_service_does_nothing()
    {
        var old = Seg(1, "a", 100);
        var newest = Seg(2, "a", 1);
        var store = new FakeStore([old, newest]);
        var pass = Pass(store, Roomy);
        var svc = new RetentionHostedService(false, 5, () => pass, TimeProvider.System, NullLogger<RetentionHostedService>.Instance);
        await svc.StartAsync(TestContext.Current.CancellationToken);
        await svc.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(File.Exists(old.Path));
        Assert.Equal(2, store.Rows.Count);
    }

    [Fact]
    public async Task Enabled_hosted_service_runs_a_pass_and_survives_a_failing_one()
    {
        var old = Seg(1, "a", 100);
        var newest = Seg(2, "a", 1);
        var store = new FakeStore([old, newest]);
        var pass = Pass(store, Roomy);
        var calls = 0;
        var svc = new RetentionHostedService(true, 5, () => ++calls == 1 ? throw new InvalidOperationException("boom") : pass,
            TimeProvider.System, NullLogger<RetentionHostedService>.Instance);
        await svc.StartAsync(TestContext.Current.CancellationToken);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        await svc.StopAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, calls); // the failed first pass did not stop the loop; the next tick is 5s away
    }
}
