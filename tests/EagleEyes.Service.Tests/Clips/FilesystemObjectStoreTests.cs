using EagleEyes.Service.Clips;

namespace EagleEyes.Service.Tests.Clips;

public sealed class FilesystemObjectStoreTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-objstore-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    [Fact]
    public async Task Put_then_read_round_trips_and_leaves_no_temp_file()
    {
        var store = new FilesystemObjectStore(_dir);
        var key = await store.PutAsync("site/cam/evt/clip.mp4", new MemoryStream([1, 2, 3]), "video/mp4", Ct);
        Assert.Equal("site/cam/evt/clip.mp4", key);
        await using var read = (await store.OpenReadAsync(key, Ct))!;
        var ms = new MemoryStream();
        await read.CopyToAsync(ms, Ct);
        Assert.Equal(new byte[] { 1, 2, 3 }, ms.ToArray());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Put_replaces_an_existing_object()
    {
        var store = new FilesystemObjectStore(_dir);
        await store.PutAsync("a/b", new MemoryStream([1, 1, 1, 1]), "x", Ct);
        await store.PutAsync("a/b", new MemoryStream([9]), "x", Ct);
        await using var read = (await store.OpenReadAsync("a/b", Ct))!;
        Assert.Equal(1, read.Length);
    }

    [Fact]
    public async Task Missing_key_reads_as_null()
    {
        var store = new FilesystemObjectStore(_dir);
        Assert.Null(await store.OpenReadAsync("no/such/key", Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("/abs/key")]
    [InlineData("../escape")]
    [InlineData("a/../../escape")]
    [InlineData("a/..")]
    [InlineData("a\\..\\..\\escape")]
    [InlineData(".")]
    public async Task Bad_keys_are_rejected_for_write_and_read(string key)
    {
        var store = new FilesystemObjectStore(_dir);
        await Assert.ThrowsAsync<ArgumentException>(() => store.PutAsync(key, new MemoryStream([1]), "x", Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.OpenReadAsync(key, Ct));
    }

    [Fact]
    public async Task A_dotdot_that_stays_inside_the_root_is_allowed()
    {
        var store = new FilesystemObjectStore(_dir);
        await store.PutAsync("a/../b", new MemoryStream([1]), "x", Ct);
        Assert.NotNull(await store.OpenReadAsync("b", Ct));
    }
}
