using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Data.Tests;

/// <summary>
/// The column holds whole microseconds; DateTimeOffset holds 100 ns ticks. These tests build the
/// finer value explicitly, because the macOS clock happens to deliver whole microseconds and would
/// hide the defect.
/// </summary>
public sealed class StoredPrecisionTests : IDisposable
{
    private readonly TestDb _db = new();
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

    // Ends in 7 ticks: 0.1234567 s, one digit finer than the column.
    private static readonly DateTimeOffset Fine = T0.AddTicks(1_234_567);

    public void Dispose() => _db.Dispose();

    [Fact]
    public void ToStoredPrecision_truncates_and_does_not_round()
    {
        var up = T0.AddTicks(1_234_569); // would round up to ...457 us
        Assert.Equal(T0.AddTicks(1_234_560), EagleEyesDbContext.ToStoredPrecision(up));
        Assert.Equal(T0.AddTicks(1_234_560), EagleEyesDbContext.ToStoredPrecision(Fine));
        Assert.True(EagleEyesDbContext.ToStoredPrecision(up) <= up);
    }

    [Fact]
    public void ToStoredPrecision_is_idempotent()
    {
        var once = EagleEyesDbContext.ToStoredPrecision(Fine);
        Assert.Equal(once, EagleEyesDbContext.ToStoredPrecision(once));
        Assert.Equal(T0, EagleEyesDbContext.ToStoredPrecision(T0));
    }

    [Fact]
    public void ToStoredPrecision_equals_the_text_round_trip()
    {
        Assert.NotEqual(0, Fine.Ticks % 10);
        Assert.Equal(
            EagleEyesDbContext.ToStoredPrecision(Fine),
            EagleEyesDbContext.FromText(EagleEyesDbContext.ToText(Fine)));
    }

    [Fact]
    public void ToStoredPrecision_returns_utc_for_a_negative_offset_input()
    {
        var local = Fine.ToOffset(TimeSpan.FromHours(-5));
        var stored = EagleEyesDbContext.ToStoredPrecision(local);

        Assert.Equal(TimeSpan.Zero, stored.Offset);
        Assert.Equal(EagleEyesDbContext.ToStoredPrecision(Fine), stored);
        Assert.Equal(stored, EagleEyesDbContext.FromText(EagleEyesDbContext.ToText(local)));
    }

    [Fact]
    public async Task A_sub_microsecond_event_time_is_equal_tracked_and_read_back()
    {
        using (var c = _db.OpenRaw())
        {
            Seeder.SiteAndCameras(c, 1, T0);
        }

        var cameraId = Seeder.CameraName(1);
        Data.Event tracked;
        await using (var db = _db.NewContext())
        {
            tracked = TestDb.NewEvent("evt-fine", cameraId, Fine);
            tracked.ReceivedAt = Fine.AddTicks(3);
            db.Events.Add(tracked);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var fresh = _db.NewContext();
        var read = await fresh.Events.AsNoTracking().SingleAsync(e => e.EventId == "evt-fine", TestContext.Current.CancellationToken);

        Assert.Equal(read.TsUtc, tracked.TsUtc);
        Assert.Equal(read.ReceivedAt, tracked.ReceivedAt);
        Assert.Equal(EagleEyesDbContext.ToStoredPrecision(Fine), read.TsUtc);
    }

    [Fact]
    public async Task The_backstop_covers_another_table_and_a_nullable_instant_on_update()
    {
        using (var c = _db.OpenRaw())
        {
            Seeder.SiteAndCameras(c, 1, T0);
        }

        var cameraId = Seeder.CameraName(1);
        await using var db = _db.NewContext();
        var segment = new RecordingSegment { CameraId = cameraId, Path = "a.mp4", StartedAt = Fine };
        db.RecordingSegments.Add(segment);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        segment.EndedAt = Fine.AddTicks(5_000_009); // Modified, nullable property, seventh digit set
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        await using var fresh = _db.NewContext();
        var read = await fresh.RecordingSegments.AsNoTracking().SingleAsync(TestContext.Current.CancellationToken);

        Assert.Equal(read.StartedAt, segment.StartedAt);
        Assert.Equal(read.EndedAt, segment.EndedAt);
        Assert.Equal(0, segment.StartedAt.Ticks % 10);
        Assert.Equal(0, segment.EndedAt!.Value.Ticks % 10);
    }

    [Fact]
    public void The_synchronous_save_normalises_too()
    {
        using (var c = _db.OpenRaw())
        {
            Seeder.SiteAndCameras(c, 1, T0);
        }

        using var db = _db.NewContext();
        var segment = new RecordingSegment { CameraId = Seeder.CameraName(1), Path = "b.mp4", StartedAt = Fine };
        db.RecordingSegments.Add(segment);
        db.SaveChanges();

        Assert.Equal(0, segment.StartedAt.Ticks % 10);
    }
}
