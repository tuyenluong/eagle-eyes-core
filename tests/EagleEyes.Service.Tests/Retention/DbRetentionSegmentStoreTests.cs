using EagleEyes.Data;
using EagleEyes.Service.Retention;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Service.Tests.Retention;

/// <summary>The retention store against a real migrated database file (SQLite, the database the service uses).</summary>
public sealed class DbRetentionSegmentStoreTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-retstore-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private async Task<DbContextOptions<EagleEyesDbContext>> CreateAsync()
    {
        Directory.CreateDirectory(_dir);
        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        await using var db = new EagleEyesDbContext(options);
        await db.Database.MigrateAsync(Ct);
        db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
        db.Cameras.Add(new Camera { CameraId = "cam-1", SiteId = "site-test", Name = "cam-1", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        return options;
    }

    private static RecordingSegment Row(string name, DateTimeOffset? ended, long size) => new()
    {
        CameraId = "cam-1",
        Path = "/rec/cam-1/" + name,
        StartedAt = Start,
        EndedAt = ended,
        SizeBytes = size,
    };

    [Fact]
    public async Task Closed_rows_are_listed_open_rows_are_not_and_delete_removes_one_row()
    {
        var options = await CreateAsync();
        await using (var db = new EagleEyesDbContext(options))
        {
            db.RecordingSegments.AddRange(
                Row("a.ts", Start.AddSeconds(60), 111),
                Row("b.ts", Start.AddSeconds(120), 222),
                Row("open.ts", null, 0));
            await db.SaveChangesAsync(Ct);
        }

        var store = new DbRetentionSegmentStore(options);
        var listed = await store.LoadAsync(Ct);

        Assert.Equal(["/rec/cam-1/a.ts", "/rec/cam-1/b.ts"], listed.Select(r => r.Path).Order().ToArray());
        var a = listed.Single(r => r.Path.EndsWith("a.ts", StringComparison.Ordinal));
        Assert.Equal("cam-1", a.CameraId);
        Assert.Equal(Start, a.StartedAt);
        Assert.Equal(Start.AddSeconds(60), a.EndedAt);
        Assert.Equal(111, a.SizeBytes);

        await store.DeleteAsync(a.Id, Ct);
        await store.DeleteAsync(a.Id, Ct); // a row already gone is fine

        var after = await store.LoadAsync(Ct);
        Assert.Equal(["/rec/cam-1/b.ts"], after.Select(r => r.Path).ToArray());
        await using var check = new EagleEyesDbContext(options);
        Assert.Equal(2, await check.RecordingSegments.CountAsync(Ct)); // the open row is untouched
    }
}
