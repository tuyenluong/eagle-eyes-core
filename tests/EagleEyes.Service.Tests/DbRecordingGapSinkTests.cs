using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>
/// The database gap sink against a real migrated SQLite file: what is written reads back, and what
/// the schema refuses leaves no row behind.
/// </summary>
public sealed class DbRecordingGapSinkTests : IAsyncDisposable
{
    private const string TestCamera = "cam-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-gaps-" + Guid.NewGuid().ToString("N")[..8]);

    // A sub-microsecond tail (7 ticks) so the test sees the precision the column really keeps.
    private static readonly DateTimeOffset Start = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.FromHours(-5)).AddTicks(1_234_567);
    private static readonly DateTimeOffset End = Start.AddSeconds(42);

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
        db.Cameras.Add(new Data.Camera { CameraId = TestCamera, SiteId = "site-test", Name = TestCamera, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
        return options;
    }

    private static DbRecordingGapSink Sink(DbContextOptions<EagleEyesDbContext> options) =>
        new(options, NullLogger<DbRecordingGapSink>.Instance);

    private static async Task<List<Data.RecordingGap>> GapsAsync(DbContextOptions<EagleEyesDbContext> options)
    {
        await using var db = new EagleEyesDbContext(options);
        return await db.RecordingGaps.AsNoTracking().OrderBy(g => g.RecordingGapId).ToListAsync(Ct);
    }

    [Fact]
    public async Task A_written_gap_reads_back_with_the_same_camera_times_reason_and_detail()
    {
        var options = await CreateAsync();

        await Sink(options).RecordAsync(new CameraId(TestCamera), Start, End, GapReason.ProcessExited, "exit code 1: connection refused", Ct);

        var gap = Assert.Single(await GapsAsync(options));
        Assert.Equal(TestCamera, gap.CameraId);
        Assert.Equal(EagleEyesDbContext.ToStoredPrecision(Start), gap.StartedAt);
        Assert.Equal(EagleEyesDbContext.ToStoredPrecision(End), gap.EndedAt);
        Assert.Equal(TimeSpan.Zero, gap.StartedAt.Offset);
        Assert.Equal(GapReason.ProcessExited, gap.Reason);
        Assert.Equal("exit code 1: connection refused", gap.Detail);
    }

    [Fact]
    public async Task A_null_detail_stays_null()
    {
        var options = await CreateAsync();

        await Sink(options).RecordAsync(new CameraId(TestCamera), Start, End, GapReason.Unknown, null, Ct);

        var gap = Assert.Single(await GapsAsync(options));
        Assert.Null(gap.Detail);
        Assert.Equal(GapReason.Unknown, gap.Reason);
    }

    [Fact]
    public async Task An_overlong_detail_is_cut_to_the_maximum()
    {
        var options = await CreateAsync();
        var detail = new string('x', DbRecordingGapSink.MaxDetailLength + 500);

        await Sink(options).RecordAsync(new CameraId(TestCamera), Start, End, GapReason.ProcessExited, detail, Ct);

        var gap = Assert.Single(await GapsAsync(options));
        Assert.Equal(detail[..DbRecordingGapSink.MaxDetailLength], gap.Detail);
    }

    [Theory]
    [InlineData(0)]     // end == start
    [InlineData(-10)]   // end one microsecond before start
    [InlineData(3)]     // end after start in memory, but the same microsecond once stored
    public async Task An_end_not_after_the_start_throws_and_writes_nothing(long endOffsetTicks)
    {
        var options = await CreateAsync();
        var start = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero).AddTicks(10);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            Sink(options).RecordAsync(new CameraId(TestCamera), start, start.AddTicks(endOffsetTicks), GapReason.ProcessExited, null, Ct));

        Assert.Empty(await GapsAsync(options));
    }

    [Fact]
    public async Task An_unknown_camera_is_refused_by_the_foreign_key_and_writes_nothing()
    {
        var options = await CreateAsync();

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() =>
            Sink(options).RecordAsync(new CameraId("cam-missing"), Start, End, GapReason.ProcessExited, null, Ct));

        Assert.Contains("FOREIGN KEY", ex.InnerException?.Message ?? ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(await GapsAsync(options));
    }

    [Fact]
    public async Task Two_gaps_for_one_camera_are_both_stored()
    {
        var options = await CreateAsync();
        var sink = Sink(options);
        var camera = new CameraId(TestCamera);

        await sink.RecordAsync(camera, Start, End, GapReason.ProcessExited, "first", Ct);
        await sink.RecordAsync(camera, End.AddMinutes(1), End.AddMinutes(2), GapReason.CameraUnreachable, "second", Ct);

        var gaps = await GapsAsync(options);
        Assert.Equal(2, gaps.Count);
        Assert.All(gaps, g => Assert.Equal(TestCamera, g.CameraId));
        Assert.Equal(new[] { "first", "second" }, gaps.Select(g => g.Detail));
        Assert.Equal(new[] { GapReason.ProcessExited, GapReason.CameraUnreachable }, gaps.Select(g => g.Reason));
    }
}
