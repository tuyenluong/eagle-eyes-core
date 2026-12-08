using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using EagleEyes.Service.Events;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>
/// A wire timestamp whose tick count is not a whole microsecond, which is what the Windows clock
/// delivers, driven through the real ingest path.
/// </summary>
public sealed class StoredPrecisionIngestTests : IAsyncDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-precision-" + Guid.NewGuid().ToString("N")[..8]);

    public ValueTask DisposeAsync()
    {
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
        db.Cameras.Add(new Data.Camera { CameraId = "cam-1", SiteId = "site-test", Name = "cam-1", CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        return options;
    }

    // 123,456,700 ns after the second: 1,234,567 ticks, seven digits.
    private static AiEvent Fine(string id) => new()
    {
        SchemaVersion = EventSchema.CurrentVersion,
        EventId = id,
        CameraId = "cam-1",
        ModuleIdVersion = "fake-detector@0.0.1",
        Class = "person",
        TsUtc = new Timestamp { Seconds = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds(), Nanos = 123_456_700 },
        Pts = Duration.FromTimeSpan(TimeSpan.FromSeconds(12)),
        Confidence = 0.9,
        Bbox = new BoundingBox { Left = 0.1, Top = 0.1, Right = 0.4, Bottom = 0.5 },
    };

    [Fact]
    public async Task A_replay_with_a_sub_microsecond_tail_is_a_duplicate_not_a_frame_time_conflict()
    {
        var options = await CreateAsync();
        var counters = new EventCounters();
        var ingestor = new EventIngestor(new EventStore(options, NullLogger<EventStore>.Instance), counters, NullLogger<EventIngestor>.Instance);
        var wire = Fine("fine-1");
        Assert.NotEqual(0, wire.TsUtc.ToDateTimeOffset().Ticks % 10); // the Windows condition is really present

        Assert.Equal(EventOutcome.Stored, await ingestor.IngestAsync(wire, Ct));
        Assert.Equal(EventOutcome.DuplicateIgnored, await ingestor.IngestAsync(Fine("fine-1"), Ct));
        Assert.Equal(0, counters.Count(EventOutcome.DuplicateConflict));
    }

    [Fact]
    public async Task The_mapped_row_already_carries_exactly_what_the_database_holds()
    {
        var options = await CreateAsync();
        var wire = Fine("fine-2");
        var received = new DateTimeOffset(2026, 12, 8, 4, 0, 1, TimeSpan.FromHours(-5)).AddTicks(7);

        var mapped = EventRowMapper.ToRow(wire, received);
        Assert.Equal(0, mapped.TsUtc.Ticks % 10);
        Assert.Equal(0, mapped.ReceivedAt.Ticks % 10);

        var store = new EventStore(options, NullLogger<EventStore>.Instance);
        Assert.Equal(EventOutcome.Stored, (await store.StoreAsync(wire, received, Ct)).Outcome);

        await using var db = new EagleEyesDbContext(options);
        var row = await db.Events.AsNoTracking().SingleAsync(e => e.EventId == "fine-2", Ct);
        Assert.Equal(mapped.TsUtc, row.TsUtc);
        Assert.Equal(mapped.ReceivedAt, row.ReceivedAt);
        Assert.Empty(EventRowMapper.Differences(row, mapped));
    }
}
