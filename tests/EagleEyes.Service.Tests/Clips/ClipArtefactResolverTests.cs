using EagleEyes.Core;
using EagleEyes.Service.Clips;

namespace EagleEyes.Service.Tests.Clips;

public sealed class ClipArtefactResolverTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-resolver-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private sealed class FakeStore(Dictionary<string, byte[]> objects) : IObjectStore
    {
        public SeamVersion Version => new(IObjectStore.CurrentVersion);
        public Task<string> PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult<Stream?>(objects.TryGetValue(key, out var b) ? new MemoryStream(b) : null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task Empty_reference_is_not_set_for_both(string? clipRef)
    {
        var r = await new ClipArtefactResolver(new FakeStore([])).ResolveAsync(clipRef, Ct);
        Assert.Equal(ArtefactState.NotSet, r.Clip.State);
        Assert.Equal(ArtefactState.NotSet, r.Snapshot.State);
        Assert.Null(r.Clip.Key);
    }

    [Fact]
    public async Task Existing_objects_are_present_with_size()
    {
        var store = new FakeStore(new() { ["c/1/clip.mp4"] = new byte[10], ["c/1/snapshot.jpg"] = new byte[3] });
        var r = await new ClipArtefactResolver(store).ResolveAsync("c/1/clip.mp4", Ct);
        Assert.Equal(new ArtefactStatus(ArtefactState.Present, "c/1/clip.mp4", 10), r.Clip);
        Assert.Equal(new ArtefactStatus(ArtefactState.Present, "c/1/snapshot.jpg", 3), r.Snapshot);
    }

    [Fact]
    public async Task Set_reference_with_gone_object_is_missing_and_independent_per_artefact()
    {
        var store = new FakeStore(new() { ["c/1/snapshot.jpg"] = new byte[3] });
        var r = await new ClipArtefactResolver(store).ResolveAsync("c/1/clip.mp4", Ct);
        Assert.Equal(new ArtefactStatus(ArtefactState.Missing, "c/1/clip.mp4", null), r.Clip);
        Assert.Equal(ArtefactState.Present, r.Snapshot.State);
    }

    [Fact]
    public async Task Real_store_reports_a_clip_deleted_from_disk_as_missing_with_its_key()
    {
        var store = new FilesystemObjectStore(_dir);
        await store.PutAsync("cam-1/7/clip.mp4", new MemoryStream(new byte[100]), "video/mp4", Ct);
        await store.PutAsync("cam-1/7/snapshot.jpg", new MemoryStream(new byte[5]), "image/jpeg", Ct);
        var resolver = new ClipArtefactResolver(store);

        var before = await resolver.ResolveAsync("cam-1/7/clip.mp4", Ct);
        Assert.Equal(100, before.Clip.SizeBytes);

        File.Delete(Path.Combine(_dir, "cam-1", "7", "clip.mp4"));
        var after = await resolver.ResolveAsync("cam-1/7/clip.mp4", Ct);
        Assert.Equal(ArtefactState.Missing, after.Clip.State);
        Assert.Equal("cam-1/7/clip.mp4", after.Clip.Key);
        Assert.Equal(ArtefactState.Present, after.Snapshot.State);
    }
}
