using EagleEyes.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Data.Tests;

/// <summary>A migrated SQLite file in a temp directory, deleted on dispose.</summary>
public sealed class TestDb : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-data-" + Guid.NewGuid().ToString("N"));

    public TestDb(bool migrate = true)
    {
        Directory.CreateDirectory(_dir);
        Path_ = Path.Combine(_dir, "vms.db");
        if (migrate)
        {
            using var db = NewContext();
            db.Database.Migrate();
            db.Dispose();
            SqliteConnection.ClearAllPools(); // a pooled WAL connection would block switching journal mode in the control test
        }
    }

    public string Path_ { get; }

    public EagleEyesDbContext NewContext(int busyTimeoutMs = EagleEyesDb.BusyTimeoutMs) =>
        new(EagleEyesDb.Options(Path_, busyTimeoutMs));

    public SqliteConnection OpenRaw(int busyTimeoutMs = EagleEyesDb.BusyTimeoutMs)
    {
        var c = new SqliteConnection($"Data Source={Path_};Pooling=False;Default Timeout={Math.Max(1, busyTimeoutMs / 1000)}");
        c.Open();
        Exec(c, $"PRAGMA busy_timeout={busyTimeoutMs}; PRAGMA foreign_keys=ON;");
        return c;
    }

    public static void Exec(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static T Scalar<T>(SqliteConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return (T)Convert.ChangeType(cmd.ExecuteScalar()!, typeof(T));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    public static Event NewEvent(string eventId, string cameraId, DateTimeOffset ts) => new()
    {
        EventId = eventId,
        CameraId = cameraId,
        ModuleIdVersion = "person-detector@2.3.1",
        EventClass = "person",
        TsUtc = ts,
        Confidence = 0.9,
        BboxLeft = 0.1, BboxTop = 0.1, BboxRight = 0.4, BboxBottom = 0.8,
        SchemaVersion = 1,
        ReceivedAt = ts,
    };
}
