using EagleEyes.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Data.Tests;

public sealed class SchemaTests : IDisposable
{
    private readonly TestDb _db = new();
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

    public void Dispose() => _db.Dispose();

    private void SeedCamera()
    {
        using var c = _db.OpenRaw();
        Seeder.SiteAndCameras(c, 1, T0);
    }

    [Fact]
    public void Migrations_apply_and_match_the_model()
    {
        using var db = _db.NewContext();
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Empty(db.Database.GetPendingMigrations());
    }

    [Fact]
    public void Second_insert_of_the_same_event_id_fails_in_the_database()
    {
        SeedCamera();
        using (var db = _db.NewContext())
        {
            db.Events.Add(TestDb.NewEvent("evt-1", "cam-01", T0));
            db.SaveChanges();
        }

        // A fresh context has no tracked entity, so only the database can refuse this.
        using var db2 = _db.NewContext();
        db2.Events.Add(TestDb.NewEvent("evt-1", "cam-01", T0.AddSeconds(1)));
        var ex = Assert.Throws<DbUpdateException>(() => db2.SaveChanges());
        var sqlite = Assert.IsType<SqliteException>(ex.InnerException);
        Assert.Equal(19, sqlite.SqliteErrorCode); // SQLITE_CONSTRAINT
        Assert.Contains("UNIQUE constraint failed: events.event_id", sqlite.Message);

        using var check = _db.OpenRaw();
        Assert.Equal(1, TestDb.Scalar<int>(check, "SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public void Event_id_uniqueness_is_a_unique_index()
    {
        using var c = _db.OpenRaw();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name, \"unique\" FROM pragma_index_list('events')";
        using var r = cmd.ExecuteReader();
        var found = false;
        while (r.Read())
        {
            if (r.GetInt32(1) == 1)
            {
                using var c2 = _db.OpenRaw();
                var cols = TestDb.Scalar<string>(c2, $"SELECT group_concat(name) FROM pragma_index_info('{r.GetString(0)}')");
                found |= cols == "event_id";
            }
        }
        Assert.True(found, "no UNIQUE index on events(event_id)");
    }

    [Theory]
    [InlineData("recording_segments", "ix_recording_segments_camera_id_started_at", "camera_id,started_at")]
    [InlineData("events", "ix_events_camera_id_ts_utc", "camera_id,ts_utc")]
    public void Playback_indexes_exist_with_the_right_columns(string table, string index, string columns)
    {
        using var c = _db.OpenRaw();
        Assert.Equal(columns, TestDb.Scalar<string>(c, $"SELECT group_concat(name) FROM (SELECT name FROM pragma_index_info('{index}') ORDER BY seqno)"));
        Assert.Equal(1, TestDb.Scalar<int>(c, $"SELECT COUNT(*) FROM pragma_index_list('{table}') WHERE name='{index}'"));
    }

    [Fact]
    public void Wal_is_on_and_pragmas_are_applied_on_every_connection()
    {
        using var db = _db.NewContext();
        db.Database.OpenConnection(); // goes through EF, so the interceptor runs (a raw DbConnection.Open() would not)
        var conn = db.Database.GetDbConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode";
        Assert.Equal("wal", cmd.ExecuteScalar());
        cmd.CommandText = "PRAGMA busy_timeout";
        Assert.Equal((long)EagleEyesDb.BusyTimeoutMs, cmd.ExecuteScalar());
        cmd.CommandText = "PRAGMA foreign_keys";
        Assert.Equal(1L, cmd.ExecuteScalar());
    }

    [Fact]
    public void Timestamps_round_trip_as_fixed_width_utc_text_and_sort_chronologically()
    {
        SeedCamera();
        // Instants with and without a fractional part, and one given in a non-UTC offset.
        var instants = new[]
        {
            T0, T0.AddMilliseconds(500), T0.AddSeconds(1), T0.AddTicks(10), new DateTimeOffset(2026, 12, 8, 11, 0, 0, TimeSpan.FromHours(7)),
        };
        using (var db = _db.NewContext())
        {
            for (var i = 0; i < instants.Length; i++)
            {
                db.Events.Add(TestDb.NewEvent($"e{i}", "cam-01", instants[i]));
            }
            db.SaveChanges();
        }

        using var c = _db.OpenRaw();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT ts_utc FROM events ORDER BY ts_utc";
        var raw = new List<string>();
        using (var r = cmd.ExecuteReader()) { while (r.Read()) raw.Add(r.GetString(0)); }
        Assert.All(raw, s => Assert.Equal(27, s.Length));
        Assert.All(raw, s => Assert.EndsWith("Z", s));
        Assert.Equal("2026-12-08T04:00:00.000000Z", raw[0]);

        using var db2 = _db.NewContext();
        var back = db2.Events.AsNoTracking().OrderBy(e => e.TsUtc).Select(e => e.TsUtc).ToList();
        Assert.Equal(instants.Select(i => i.UtcDateTime).Order().ToList(), back.Select(i => i.UtcDateTime).ToList());
        Assert.All(back, b => Assert.Equal(TimeSpan.Zero, b.Offset));
        // Lexical order in the table equals chronological order.
        Assert.Equal(raw.Order(StringComparer.Ordinal).ToList(), raw);
    }

    [Fact]
    public void Bbox_outside_normalised_range_is_refused()
    {
        SeedCamera();
        using var db = _db.NewContext();
        var e = TestDb.NewEvent("bad-bbox", "cam-01", T0);
        e.BboxRight = 1.5;
        db.Events.Add(e);
        Assert.Throws<DbUpdateException>(() => db.SaveChanges());
    }

    [Fact]
    public void Event_for_an_unknown_camera_is_refused_by_the_foreign_key()
    {
        using var db = _db.NewContext();
        db.Events.Add(TestDb.NewEvent("orphan", "no-such-camera", T0));
        Assert.Throws<DbUpdateException>(() => db.SaveChanges());
    }

    [Fact]
    public void Clip_snapshot_streams_and_retention_round_trip()
    {
        SeedCamera();
        using (var db = _db.NewContext())
        {
            db.CameraStreams.Add(new CameraStream { CameraId = "cam-01", Kind = StreamKind.Main, RtspUrl = "rtsp://mediamtx/cam-01/main" });
            db.Events.Add(TestDb.NewEvent("evt-c", "cam-01", T0));
            db.SaveChanges();
            db.Clips.Add(new Clip { EventId = "evt-c", CameraId = "cam-01", ObjectKey = "site-1/cam-01/evt-c/clip.mp4", StartedAt = T0.AddSeconds(-5), EndedAt = T0.AddSeconds(10), SizeBytes = 1000 });
            db.Snapshots.Add(new Snapshot { EventId = "evt-c", ObjectKey = "site-1/cam-01/evt-c/snap.jpg", CapturedAt = T0, SizeBytes = 10 });
            db.RetentionPolicies.Add(new RetentionPolicy { SiteId = Seeder.SiteId, Target = RetentionTarget.RecordingVolume, MaxAgeDays = 30, MaxSizeBytes = 1L << 40 });
            db.SaveChanges();
        }

        using var db2 = _db.NewContext();
        Assert.Equal(StreamKind.Main, db2.CameraStreams.Single().Kind);
        Assert.Equal("evt-c", db2.Clips.Single().EventId);
        Assert.Single(db2.Snapshots);
        Assert.Equal(RetentionTarget.RecordingVolume, db2.RetentionPolicies.Single().Target);
        using var c = _db.OpenRaw();
        Assert.Equal("Main", TestDb.Scalar<string>(c, "SELECT kind FROM camera_streams"));

        // A second retention row for the same site and target is refused.
        db2.RetentionPolicies.Add(new RetentionPolicy { SiteId = Seeder.SiteId, Target = RetentionTarget.RecordingVolume, MaxAgeDays = 1 });
        Assert.Throws<DbUpdateException>(() => db2.SaveChanges());
    }
}
