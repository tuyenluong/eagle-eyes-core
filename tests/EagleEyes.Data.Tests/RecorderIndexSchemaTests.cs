using EagleEyes.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace EagleEyes.Data.Tests;

/// <summary>Segment frame count and start clock, and the recording_gaps table.</summary>
public sealed class RecorderIndexSchemaTests : IDisposable
{
    private const string RecorderIndexMigration = "20261208162435_RecorderIndexSchema";
    private const string InitialMigration = "20261208052938_InitialPocSchema";
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

    private readonly TestDb _db = new();

    public void Dispose() => _db.Dispose();

    private void SeedCamera()
    {
        using var c = _db.OpenRaw();
        Seeder.SiteAndCameras(c, 1, T0);
    }

    private static SqliteException ConstraintFailure(SqliteConnection c, string sql)
    {
        var ex = Assert.Throws<SqliteException>(() => TestDb.Exec(c, sql));
        Assert.Equal(19, ex.SqliteErrorCode); // SQLITE_CONSTRAINT
        return ex;
    }

    [Fact]
    public void Segment_round_trips_frame_count_and_start_clock()
    {
        SeedCamera();
        using (var db = _db.NewContext())
        {
            db.RecordingSegments.Add(new RecordingSegment
            {
                CameraId = Seeder.CameraName(1), Path = "a.mp4", StartedAt = T0, EndedAt = T0.AddSeconds(60),
                SizeBytes = 1, FrameCount = 1_500, StartClock = SegmentStartClock.File,
            });
            db.RecordingSegments.Add(new RecordingSegment
            {
                CameraId = Seeder.CameraName(1), Path = "b.mp4", StartedAt = T0.AddSeconds(60),
            });
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            var rows = db.RecordingSegments.AsNoTracking().OrderBy(s => s.StartedAt).ToList();
            Assert.Equal(1_500, rows[0].FrameCount);
            Assert.Equal(SegmentStartClock.File, rows[0].StartClock);
            Assert.Null(rows[1].FrameCount);
            Assert.Equal(SegmentStartClock.Wall, rows[1].StartClock);
        }

        using var c = _db.OpenRaw();
        Assert.Equal("File", TestDb.Scalar<string>(c, "SELECT start_clock FROM recording_segments WHERE path='a.mp4'"));
        Assert.Equal("Wall", TestDb.Scalar<string>(c, "SELECT start_clock FROM recording_segments WHERE path='b.mp4'"));
    }

    [Fact]
    public void Gap_round_trips_with_microsecond_timestamps()
    {
        SeedCamera();
        var start = T0.AddTicks(1_234_560);
        var end = T0.AddSeconds(42).AddTicks(7);
        using (var db = _db.NewContext())
        {
            db.RecordingGaps.Add(new RecordingGap
            {
                CameraId = Seeder.CameraName(1), StartedAt = start, EndedAt = end,
                Reason = GapReason.CameraUnreachable, Detail = "exit code 1",
            });
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
        {
            var gap = db.RecordingGaps.AsNoTracking().Single();
            Assert.Equal(start, gap.StartedAt);
            Assert.Equal(EagleEyesDbContext.ToStoredPrecision(end), gap.EndedAt);
            Assert.Equal(TimeSpan.Zero, gap.StartedAt.Offset);
            Assert.Equal(GapReason.CameraUnreachable, gap.Reason);
            Assert.Equal("exit code 1", gap.Detail);
        }

        using var c = _db.OpenRaw();
        Assert.Equal("2026-12-08T04:00:00.123456Z", TestDb.Scalar<string>(c, "SELECT started_at FROM recording_gaps"));
        Assert.Equal("CameraUnreachable", TestDb.Scalar<string>(c, "SELECT reason FROM recording_gaps"));
    }

    [Fact]
    public void Gap_without_detail_is_stored_with_null_detail()
    {
        SeedCamera();
        using (var db = _db.NewContext())
        {
            db.RecordingGaps.Add(new RecordingGap
            {
                CameraId = Seeder.CameraName(1), StartedAt = T0, EndedAt = T0.AddSeconds(1), Reason = GapReason.Unknown,
            });
            db.SaveChanges();
        }

        using var c = _db.OpenRaw();
        Assert.Equal(1, TestDb.Scalar<int>(c, "SELECT COUNT(*) FROM recording_gaps WHERE detail IS NULL AND reason='Unknown'"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Database_refuses_a_gap_that_does_not_end_after_it_starts(int endOffsetMicroseconds)
    {
        SeedCamera();
        using var db = _db.NewContext();
        db.RecordingGaps.Add(new RecordingGap
        {
            CameraId = Seeder.CameraName(1), StartedAt = T0, EndedAt = T0.AddTicks(endOffsetMicroseconds * 10L),
            Reason = GapReason.ProcessExited,
        });
        var ex = Assert.Throws<DbUpdateException>(() => db.SaveChanges());
        var sqlite = Assert.IsType<SqliteException>(ex.InnerException);
        Assert.Equal(19, sqlite.SqliteErrorCode);
        Assert.Contains("ck_recording_gaps_ended_after_started", sqlite.Message);
    }

    [Fact]
    public void Gap_one_microsecond_long_is_accepted()
    {
        SeedCamera();
        using var db = _db.NewContext();
        db.RecordingGaps.Add(new RecordingGap
        {
            CameraId = Seeder.CameraName(1), StartedAt = T0, EndedAt = T0.AddTicks(10), Reason = GapReason.ServiceDown,
        });
        db.SaveChanges();
        Assert.Equal(1, db.RecordingGaps.Count());
    }

    [Fact]
    public void Database_refuses_an_unknown_start_clock_written_by_raw_sql()
    {
        SeedCamera();
        using var c = _db.OpenRaw();
        var ex = ConstraintFailure(c,
            "INSERT INTO recording_segments(camera_id,path,started_at,size_bytes,start_clock) " +
            $"VALUES('{Seeder.CameraName(1)}','x.mp4','{EagleEyesDbContext.ToText(T0)}',0,'wall')");
        Assert.Contains("ck_recording_segments_start_clock", ex.Message);
        Assert.Equal(0, TestDb.Scalar<int>(c, "SELECT COUNT(*) FROM recording_segments"));
    }

    [Fact]
    public void Database_refuses_a_new_segment_that_does_not_name_its_start_clock()
    {
        SeedCamera();
        using var c = _db.OpenRaw();
        var ex = ConstraintFailure(c,
            "INSERT INTO recording_segments(camera_id,path,started_at,size_bytes) " +
            $"VALUES('{Seeder.CameraName(1)}','x.mp4','{EagleEyesDbContext.ToText(T0)}',0)");
        Assert.Contains("recording_segments.start_clock", ex.Message);
    }

    [Fact]
    public void Database_refuses_an_unknown_gap_reason_written_by_raw_sql()
    {
        SeedCamera();
        using var c = _db.OpenRaw();
        var ex = ConstraintFailure(c,
            "INSERT INTO recording_gaps(camera_id,started_at,ended_at,reason) " +
            $"VALUES('{Seeder.CameraName(1)}','{EagleEyesDbContext.ToText(T0)}','{EagleEyesDbContext.ToText(T0.AddSeconds(1))}','Crashed')");
        Assert.Contains("ck_recording_gaps_reason", ex.Message);
        Assert.Equal(0, TestDb.Scalar<int>(c, "SELECT COUNT(*) FROM recording_gaps"));
    }

    [Fact]
    public void Database_refuses_a_gap_for_an_unknown_camera()
    {
        SeedCamera();
        using var c = _db.OpenRaw();
        var ex = ConstraintFailure(c,
            "INSERT INTO recording_gaps(camera_id,started_at,ended_at,reason) " +
            $"VALUES('cam-missing','{EagleEyesDbContext.ToText(T0)}','{EagleEyesDbContext.ToText(T0.AddSeconds(1))}','Unknown')");
        Assert.Contains("FOREIGN KEY", ex.Message);
    }

    [Fact]
    public void Gap_index_exists_with_the_right_columns()
    {
        using var c = _db.OpenRaw();
        Assert.Equal("camera_id,started_at", TestDb.Scalar<string>(c,
            "SELECT group_concat(name) FROM (SELECT name FROM pragma_index_info('ix_recording_gaps_camera_id_started_at') ORDER BY seqno)"));
    }

    [Fact]
    public void Segment_written_under_the_previous_schema_reads_back_as_wall_with_no_frame_count()
    {
        using var old = new TestDb(migrate: false);
        using (var db = old.NewContext())
        {
            db.GetService<IMigrator>().Migrate(InitialMigration);
        }
        SqliteConnection.ClearAllPools();

        using (var c = old.OpenRaw())
        {
            Assert.Equal(0, TestDb.Scalar<int>(c, "SELECT COUNT(*) FROM pragma_table_info('recording_segments') WHERE name='start_clock'"));
            Seeder.SiteAndCameras(c, 1, T0);
            Seeder.Segments(c, 1, T0, TimeSpan.FromMinutes(3), 60, includeStartClock: false);
        }

        using (var db = old.NewContext())
        {
            db.Database.Migrate();
            Assert.Empty(db.Database.GetPendingMigrations());
        }
        SqliteConnection.ClearAllPools();

        using (var c = old.OpenRaw())
        {
            Assert.Equal(3, TestDb.Scalar<int>(c, "SELECT COUNT(*) FROM recording_segments"));
            Assert.Equal(3, TestDb.Scalar<int>(c, "SELECT COUNT(*) FROM recording_segments WHERE start_clock='Wall' AND frame_count IS NULL"));
        }

        using var read = old.NewContext();
        var rows = read.RecordingSegments.AsNoTracking().OrderBy(s => s.StartedAt).ToList();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, r => Assert.Equal(SegmentStartClock.Wall, r.StartClock));
        Assert.All(rows, r => Assert.Null(r.FrameCount));
        Assert.Equal(T0, rows[0].StartedAt);
    }

    [Fact]
    public void Start_failed_gap_round_trips()
    {
        SeedCamera();
        using (var db = _db.NewContext())
        {
            db.RecordingGaps.Add(new RecordingGap
            {
                CameraId = Seeder.CameraName(1), StartedAt = T0, EndedAt = T0.AddSeconds(5),
                Reason = GapReason.StartFailed, Detail = "start failed: ffmpeg not found",
            });
            db.SaveChanges();
        }

        using (var db = _db.NewContext())
            Assert.Equal(GapReason.StartFailed, db.RecordingGaps.AsNoTracking().Single().Reason);

        using var c = _db.OpenRaw();
        Assert.Equal("StartFailed", TestDb.Scalar<string>(c, "SELECT reason FROM recording_gaps"));
    }

    [Fact]
    public void Gap_written_under_the_previous_reason_list_survives_the_migration()
    {
        using var old = new TestDb(migrate: false);
        using (var db = old.NewContext())
        {
            db.GetService<IMigrator>().Migrate(RecorderIndexMigration);
        }
        SqliteConnection.ClearAllPools();

        using (var c = old.OpenRaw())
        {
            Seeder.SiteAndCameras(c, 1, T0);
            TestDb.Exec(c,
                "INSERT INTO recording_gaps(camera_id,started_at,ended_at,reason,detail) " +
                $"VALUES('{Seeder.CameraName(1)}','{EagleEyesDbContext.ToText(T0)}','{EagleEyesDbContext.ToText(T0.AddSeconds(1))}','ProcessExited','exit code 1')");
        }

        using (var db = old.NewContext())
        {
            db.Database.Migrate();
            Assert.Empty(db.Database.GetPendingMigrations());
        }
        SqliteConnection.ClearAllPools();

        using (var c = old.OpenRaw())
        {
            Assert.Equal(1, TestDb.Scalar<int>(c,
                "SELECT COUNT(*) FROM recording_gaps WHERE reason='ProcessExited' AND detail='exit code 1'"));
            TestDb.Exec(c,
                "INSERT INTO recording_gaps(camera_id,started_at,ended_at,reason) " +
                $"VALUES('{Seeder.CameraName(1)}','{EagleEyesDbContext.ToText(T0.AddSeconds(2))}','{EagleEyesDbContext.ToText(T0.AddSeconds(3))}','StartFailed')");
        }
    }
}
