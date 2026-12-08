using EagleEyes.Data;
using Microsoft.Data.Sqlite;

namespace EagleEyes.Data.Tests;

/// <summary>Bulk seeding for tests, with raw prepared inserts so hundreds of thousands of rows are quick.</summary>
public static class Seeder
{
    public const string SiteId = "site-1";

    public static string CameraName(int i) => $"cam-{i:00}";

    public static void SiteAndCameras(SqliteConnection c, int cameras, DateTimeOffset now)
    {
        TestDb.Exec(c, $"INSERT INTO sites(site_id,name,created_at) VALUES('{SiteId}','Test site','{EagleEyesDbContext.ToText(now)}')");
        for (var i = 1; i <= cameras; i++)
        {
            TestDb.Exec(c, $"INSERT INTO cameras(camera_id,site_id,name,enabled,created_at) VALUES('{CameraName(i)}','{SiteId}','{CameraName(i)}',1,'{EagleEyesDbContext.ToText(now)}')");
        }
    }

    /// <summary>
    /// Continuous back-to-back segments, <paramref name="segmentSeconds"/> long, per camera.
    /// <paramref name="includeStartClock"/> false writes rows as the schema before start_clock existed.
    /// </summary>
    public static int Segments(SqliteConnection c, int cameras, DateTimeOffset start, TimeSpan span, int segmentSeconds, bool includeStartClock = true)
    {
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        // start_clock has no database default after the migration that added it; a writer must name the clock.
        cmd.CommandText = includeStartClock
            ? "INSERT INTO recording_segments(camera_id,path,started_at,ended_at,size_bytes,start_clock) VALUES($c,$p,$s,$e,$z,'Wall')"
            : "INSERT INTO recording_segments(camera_id,path,started_at,ended_at,size_bytes) VALUES($c,$p,$s,$e,$z)";
        var pc = cmd.Parameters.Add("$c", SqliteType.Text);
        var pp = cmd.Parameters.Add("$p", SqliteType.Text);
        var ps = cmd.Parameters.Add("$s", SqliteType.Text);
        var pe = cmd.Parameters.Add("$e", SqliteType.Text);
        var pz = cmd.Parameters.Add("$z", SqliteType.Integer);
        var n = 0;
        var len = TimeSpan.FromSeconds(segmentSeconds);
        for (var cam = 1; cam <= cameras; cam++)
        {
            for (var t = start; t < start + span; t += len)
            {
                pc.Value = CameraName(cam);
                pp.Value = $"rec/{CameraName(cam)}/{t:yyyyMMdd}/{t:HHmmss}.mp4";
                ps.Value = EagleEyesDbContext.ToText(t);
                pe.Value = EagleEyesDbContext.ToText(t + len);
                pz.Value = 15_000_000L;
                cmd.ExecuteNonQuery();
                n++;
            }
        }
        tx.Commit();
        return n;
    }

    /// <summary>Events at an average of <paramref name="perCameraPerHour"/> per camera, jittered, unique ids.</summary>
    public static int Events(SqliteConnection c, int cameras, DateTimeOffset start, TimeSpan span, int perCameraPerHour, int seed = 42)
    {
        var rng = new Random(seed);
        using var tx = c.BeginTransaction();
        using var cmd = c.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO events(event_id,camera_id,module_id_version,class,ts_utc,confidence,bbox_left,bbox_top,bbox_right,bbox_bottom,schema_version,received_at) VALUES($id,$c,'person-detector@2.3.1','person',$t,0.9,0.1,0.1,0.4,0.8,1,$t)";
        var pid = cmd.Parameters.Add("$id", SqliteType.Text);
        var pc = cmd.Parameters.Add("$c", SqliteType.Text);
        var pt = cmd.Parameters.Add("$t", SqliteType.Text);
        var n = 0;
        var total = (int)(span.TotalHours * perCameraPerHour);
        for (var cam = 1; cam <= cameras; cam++)
        {
            for (var i = 0; i < total; i++)
            {
                pid.Value = $"evt-{cam}-{n}";
                pc.Value = CameraName(cam);
                pt.Value = EagleEyesDbContext.ToText(start + TimeSpan.FromTicks((long)(rng.NextDouble() * span.Ticks)));
                cmd.ExecuteNonQuery();
                n++;
            }
        }
        tx.Commit();
        return n;
    }
}
