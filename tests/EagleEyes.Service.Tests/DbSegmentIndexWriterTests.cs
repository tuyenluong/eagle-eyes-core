using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>The segment index writer against a real migrated SQLite file.</summary>
public sealed class DbSegmentIndexWriterTests : IAsyncDisposable
{
    private const string TestCamera = "cam-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-seg-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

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

    private static DbSegmentIndexWriter Writer(DbContextOptions<EagleEyesDbContext> o) =>
        new(o, NullLogger<DbSegmentIndexWriter>.Instance);

    private static ClosedSegment Segment() =>
        new("/rec/cam-1/20261208T040000Z.ts", Start, Start.AddSeconds(60));

    [Fact]
    public async Task A_closed_segment_is_written_with_its_times_and_wall_clock()
    {
        var options = await CreateAsync();

        Assert.True(await Writer(options).RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));

        await using var db = new EagleEyesDbContext(options);
        var row = await db.RecordingSegments.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(TestCamera, row.CameraId);
        Assert.Equal(Segment().Path, row.Path);
        Assert.Equal(Start, row.StartedAt);
        Assert.Equal(Start.AddSeconds(60), row.EndedAt);
        Assert.Null(row.FrameCount);
        Assert.Equal(SegmentStartClock.Wall, row.StartClock);
    }

    [Fact]
    public async Task Reporting_the_same_file_twice_writes_one_row()
    {
        var options = await CreateAsync();
        var writer = Writer(options);

        Assert.True(await writer.RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));
        Assert.False(await writer.RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));

        await using var db = new EagleEyesDbContext(options);
        Assert.Equal(1, await db.RecordingSegments.CountAsync(Ct));
    }

    [Fact]
    public async Task An_unknown_camera_is_refused_and_leaves_no_row()
    {
        var options = await CreateAsync();

        await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            Writer(options).RecordClosedAsync(new CameraId("no-such-camera"), Segment(), Ct));

        await using var db = new EagleEyesDbContext(options);
        Assert.Equal(0, await db.RecordingSegments.CountAsync(Ct));
    }

    private static async Task<long?> StoredFrameCountAsync(DbContextOptions<EagleEyesDbContext> options)
    {
        await using var db = new EagleEyesDbContext(options);
        return (await db.RecordingSegments.AsNoTracking().SingleAsync(Ct)).FrameCount;
    }

    [Fact]
    public async Task The_counted_frames_are_stored_on_the_row()
    {
        var options = await CreateAsync();
        var counter = new FakeFrameCounter(_ => Task.FromResult<long?>(900));

        Assert.True(await new DbSegmentIndexWriter(options, NullLogger<DbSegmentIndexWriter>.Instance, counter)
            .RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));

        Assert.Equal(900, await StoredFrameCountAsync(options));
        Assert.Equal([Segment().Path], counter.Paths);
    }

    [Fact]
    public async Task A_counter_that_cannot_count_leaves_the_frame_count_null()
    {
        var options = await CreateAsync();
        var counter = new FakeFrameCounter(_ => Task.FromResult<long?>(null));

        Assert.True(await new DbSegmentIndexWriter(options, NullLogger<DbSegmentIndexWriter>.Instance, counter)
            .RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));

        Assert.Null(await StoredFrameCountAsync(options));
    }

    [Fact]
    public async Task A_counter_that_throws_still_lets_the_row_be_written_without_a_count()
    {
        var options = await CreateAsync();
        var counter = new FakeFrameCounter(_ => throw new InvalidOperationException("probe broke"));

        Assert.True(await new DbSegmentIndexWriter(options, NullLogger<DbSegmentIndexWriter>.Instance, counter)
            .RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));

        Assert.Null(await StoredFrameCountAsync(options));
    }

    [Fact]
    public async Task An_already_indexed_file_is_not_counted_again()
    {
        var options = await CreateAsync();
        var counter = new FakeFrameCounter(_ => Task.FromResult<long?>(30));
        var writer = new DbSegmentIndexWriter(options, NullLogger<DbSegmentIndexWriter>.Instance, counter);

        Assert.True(await writer.RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));
        Assert.False(await writer.RecordClosedAsync(new CameraId(TestCamera), Segment(), Ct));

        Assert.Single(counter.Paths);
    }

    [Fact]
    public async Task Cancellation_during_the_count_writes_no_row()
    {
        var options = await CreateAsync();
        using var cts = new CancellationTokenSource();
        var counter = new FakeFrameCounter(ct =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<long?>(1);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DbSegmentIndexWriter(options, NullLogger<DbSegmentIndexWriter>.Instance, counter)
                .RecordClosedAsync(new CameraId(TestCamera), Segment(), cts.Token));

        await using var db = new EagleEyesDbContext(options);
        Assert.Equal(0, await db.RecordingSegments.CountAsync(Ct));
    }

    private sealed class FakeFrameCounter(Func<CancellationToken, Task<long?>> count) : ISegmentFrameCounter
    {
        public List<string> Paths { get; } = [];

        public Task<long?> CountFramesAsync(string path, CancellationToken cancellationToken)
        {
            Paths.Add(path);
            return count(cancellationToken);
        }
    }
}
