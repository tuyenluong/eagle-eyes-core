using System.Diagnostics;
using System.Globalization;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Data.Tests;

/// <summary>
/// Measures the playback lookup against a table sized from the product, not a toy table.
/// 8 cameras x 72 h x 60 s segments (Recorder note's example length) = 34,560 segments.
/// Events: 60 per camera per hour on average = 34,560 events (generous for a CCTV site).
/// </summary>
public sealed class PlaybackLookupTests(ITestOutputHelper output) : IDisposable
{
    private const int Cameras = 8;
    private const int SegmentSeconds = 60;
    private const string Segs = "ix_recording_segments_camera_id_started_at";
    private readonly TestDb _db = new();
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 0, 0, 0, TimeSpan.Zero);

    public void Dispose() => _db.Dispose();

    private static string F(double d) => d.ToString("F3", CultureInfo.InvariantCulture);

    private void Log(string line)
    {
        output.WriteLine(line);
        File.AppendAllText(Path.Combine(AppContext.BaseDirectory, "playback-measurements.txt"), line + Environment.NewLine);
    }

    private (int segments, int events) Seed(TimeSpan span)
    {
        var start = Now - span;
        using var c = _db.OpenRaw();
        Seeder.SiteAndCameras(c, Cameras, start);
        var s = Seeder.Segments(c, Cameras, start, span, SegmentSeconds);
        var e = Seeder.Events(c, Cameras, start, span, perCameraPerHour: 60);
        TestDb.Exec(c, "ANALYZE");
        return (s, e);
    }

    // The playback lookup: the last segment of this camera that started at or before the instant.
    private static RecordingSegment? Lookup(EagleEyesDbContext db, string camera, DateTimeOffset at) =>
        db.RecordingSegments.AsNoTracking()
            .Where(s => s.CameraId == camera && s.StartedAt <= at)
            .OrderByDescending(s => s.StartedAt)
            .FirstOrDefault();

    private (double medianMs, double p99Ms, double maxMs) Measure(TimeSpan span, int n = 500)
    {
        using var db = _db.NewContext();
        var rng = new Random(7);
        var start = Now - span;
        for (var i = 0; i < 20; i++) Lookup(db, "cam-01", start + TimeSpan.FromSeconds(rng.Next(0, (int)span.TotalSeconds)));
        var times = new List<double>();
        for (var i = 0; i < n; i++)
        {
            var cam = Seeder.CameraName(1 + rng.Next(Cameras));
            var at = start + TimeSpan.FromSeconds(rng.Next(0, (int)span.TotalSeconds - SegmentSeconds)) + TimeSpan.FromMilliseconds(rng.Next(0, 1000));
            var sw = Stopwatch.StartNew();
            var seg = Lookup(db, cam, at);
            sw.Stop();
            Assert.NotNull(seg);
            Assert.True(seg!.StartedAt <= at && at < seg.EndedAt, "the returned segment does not cover the instant");
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        return (times[n / 2], times[(int)(n * 0.99)], times[^1]);
    }

    private string Plan(string sql)
    {
        using var c = _db.OpenRaw();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        using var r = cmd.ExecuteReader();
        var lines = new List<string>();
        while (r.Read()) lines.Add(r.GetString(3));
        return string.Join(" | ", lines);
    }

    private const string PlanSql =
        "SELECT * FROM recording_segments WHERE camera_id='cam-03' AND started_at <= '2026-12-07T10:00:00.000000Z' ORDER BY started_at DESC LIMIT 1";

    private static bool BenchmarksEnabled => Environment.GetEnvironmentVariable("EAGLEEYES_RUN_BENCHMARKS") == "1";

    // Load-independent: correctness of the result plus the query plan. No wall-clock bound.
    private void RunScenario(string label, TimeSpan span)
    {
        var (segments, events) = Seed(span);
        Log($"[{label}] seeded {segments} recording_segments and {events} events ({Cameras} cameras, {span.TotalHours.ToString(CultureInfo.InvariantCulture)} h, {SegmentSeconds}s segments)");

        var indexedPlan = Plan(PlanSql);
        Log($"[{label}] plan with index: {indexedPlan}");
        Assert.Contains(Segs, indexedPlan);
        Assert.DoesNotContain("SCAN recording_segments", indexedPlan);
        CheckCorrectness(span);

        using (var c = _db.OpenRaw()) TestDb.Exec(c, $"DROP INDEX {Segs}");
        var noIndexPlan = Plan(PlanSql);
        Log($"[{label}] plan without index: {noIndexPlan}");
        Assert.DoesNotContain(Segs, noIndexPlan);
    }

    private void CheckCorrectness(TimeSpan span)
    {
        using var db = _db.NewContext();
        var rng = new Random(7);
        var start = Now - span;
        for (var i = 0; i < 200; i++)
        {
            var cam = Seeder.CameraName(1 + rng.Next(Cameras));
            var at = start + TimeSpan.FromSeconds(rng.Next(0, (int)span.TotalSeconds - SegmentSeconds)) + TimeSpan.FromMilliseconds(rng.Next(0, 1000));
            var seg = Lookup(db, cam, at);
            Assert.NotNull(seg);
            Assert.True(seg!.StartedAt <= at && at < seg.EndedAt, "the returned segment does not cover the instant");
        }
    }

    // Wall-clock bound: only meaningful on an idle machine. Run with EAGLEEYES_RUN_BENCHMARKS=1.
    private void RunBenchmark(string label, TimeSpan span)
    {
        Assert.SkipUnless(BenchmarksEnabled, "benchmark; set EAGLEEYES_RUN_BENCHMARKS=1 to run");
        var (segments, _) = Seed(span);
        Log($"[{label}] benchmark seeded {segments} recording_segments");
        Assert.Contains(Segs, Plan(PlanSql));
        var with = Measure(span);
        Log($"[{label}] WITH index   : median {F(with.medianMs)} ms, p99 {F(with.p99Ms)} ms, max {F(with.maxMs)} ms (500 lookups)");

        using (var c = _db.OpenRaw()) TestDb.Exec(c, $"DROP INDEX {Segs}");
        var without = Measure(span, 100);
        Log($"[{label}] WITHOUT index: median {F(without.medianMs)} ms, p99 {F(without.p99Ms)} ms, max {F(without.maxMs)} ms (100 lookups)");

        Assert.True(with.medianMs < without.medianMs, "the index did not make the lookup faster");
        Assert.True(with.p99Ms < 50, $"indexed lookup p99 {with.p99Ms} ms exceeds 50 ms");
    }

    [Fact]
    public void Playback_lookup_72_hours_8_cameras() => RunScenario("72h", TimeSpan.FromHours(72));

    [Fact]
    public void Playback_lookup_30_days_8_cameras() => RunScenario("30d", TimeSpan.FromDays(30));

    [Fact]
    [Trait("Category", "Benchmark")]
    public void Playback_lookup_72_hours_8_cameras_p99_benchmark() => RunBenchmark("72h", TimeSpan.FromHours(72));

    [Fact]
    [Trait("Category", "Benchmark")]
    public void Playback_lookup_30_days_8_cameras_p99_benchmark() => RunBenchmark("30d", TimeSpan.FromDays(30));

    [Fact]
    public void Event_timeline_query_uses_the_camera_ts_index_on_the_72_hour_table()
    {
        var span = TimeSpan.FromHours(72);
        var (_, events) = Seed(span);
        var plan = Plan("SELECT * FROM events WHERE camera_id='cam-03' AND ts_utc >= '2026-12-07T10:00:00.000000Z' AND ts_utc < '2026-12-07T11:00:00.000000Z' ORDER BY ts_utc");
        Log($"[events] plan: {plan}");
        Assert.Contains("ix_events_camera_id_ts_utc", plan);

        using var db = _db.NewContext();
        var from = new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero);
        var q = () => db.Events.AsNoTracking().Where(e => e.CameraId == "cam-03" && e.TsUtc >= from && e.TsUtc < from.AddHours(1)).OrderBy(e => e.TsUtc).ToList();
        q();
        var sw = Stopwatch.StartNew();
        var rows = q();
        sw.Stop();
        Log($"[events] one camera, one hour window of {events} events: {rows.Count} rows in {F(sw.Elapsed.TotalMilliseconds)} ms");
        Assert.NotEmpty(rows);
    }
}
