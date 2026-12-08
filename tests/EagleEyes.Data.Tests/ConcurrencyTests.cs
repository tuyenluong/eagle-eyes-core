using EagleEyes.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Data.Tests;

public sealed class ConcurrencyTests(ITestOutputHelper output) : IDisposable
{
    private readonly TestDb _db = new();
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 4, 0, 0, TimeSpan.Zero);

    public void Dispose() => _db.Dispose();

    private void SeedCamera()
    {
        using var c = _db.OpenRaw();
        Seeder.SiteAndCameras(c, 1, T0);
    }

    // A reader thread opens a read transaction and holds it while a writer thread commits.
    private static Exception? WriteWhileReaderHolds(TestDb db, int busyTimeoutMs, string reason)
    {
        using var readerHolding = new ManualResetEventSlim();
        using var writerDone = new ManualResetEventSlim();
        Exception? writeError = null;

        var reader = new Thread(() =>
        {
            using var c = db.OpenRaw(busyTimeoutMs);
            TestDb.Exec(c, "BEGIN");
            TestDb.Scalar<long>(c, "SELECT COUNT(*) FROM events"); // takes the read lock / snapshot
            readerHolding.Set();
            Assert.True(writerDone.Wait(TimeSpan.FromSeconds(30)), reason);
            TestDb.Exec(c, "COMMIT");
        });
        reader.Start();
        Assert.True(readerHolding.Wait(TimeSpan.FromSeconds(30)));

        try
        {
            using var w = db.OpenRaw(busyTimeoutMs);
            TestDb.Exec(w, "INSERT INTO events(event_id,camera_id,module_id_version,class,ts_utc,confidence,schema_version,received_at) " +
                           "VALUES('w1','cam-01','m@1','person','2026-12-08T04:00:00.000000Z',0.5,1,'2026-12-08T04:00:00.000000Z')");
        }
        catch (Exception e)
        {
            writeError = e;
        }
        finally
        {
            writerDone.Set();
            reader.Join();
        }
        return writeError;
    }

    [Fact]
    public void Control_without_WAL_a_writer_is_blocked_by_a_reader_and_throws_database_is_locked()
    {
        // Proves the test below can fail: same shape, rollback journal instead of WAL, no busy timeout.
        SeedCamera();
        using (var c = _db.OpenRaw()) TestDb.Exec(c, "PRAGMA journal_mode=DELETE");
        var ex = WriteWhileReaderHolds(_db, busyTimeoutMs: 0, "control");
        var sqlite = Assert.IsType<SqliteException>(ex);
        Assert.Equal("SQLite Error 5: 'database is locked'.", sqlite.Message);
    }

    [Fact]
    public void With_WAL_a_writer_commits_while_a_reader_holds_a_read_transaction_even_with_no_busy_timeout()
    {
        SeedCamera();
        using (var c = _db.OpenRaw()) Assert.Equal("wal", TestDb.Scalar<string>(c, "PRAGMA journal_mode=WAL"));
        var ex = WriteWhileReaderHolds(_db, busyTimeoutMs: 0, "wal");
        Assert.Null(ex);
        using var check = _db.OpenRaw();
        Assert.Equal(1, TestDb.Scalar<int>(check, "SELECT COUNT(*) FROM events"));
    }

    [Fact]
    public void Readers_polling_while_one_writer_inserts_never_see_database_is_locked()
    {
        // Free-running race: 4 reader threads query in a loop while one writer commits 2,000 events,
        // one transaction each. All start together on a barrier. Nothing is sequenced by the test.
        SeedCamera();
        const int Events = 2000;
        const int Readers = 4;
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        var writerDone = false;
        var reads = new long[Readers];
        var distinctCounts = new HashSet<long>[Readers];
        using var barrier = new Barrier(Readers + 1);

        var threads = new List<Thread>();
        for (var r = 0; r < Readers; r++)
        {
            var id = r;
            distinctCounts[id] = [];
            threads.Add(new Thread(() =>
            {
                try
                {
                    using var db = _db.NewContext();
                    barrier.SignalAndWait();
                    while (!Volatile.Read(ref writerDone))
                    {
                        distinctCounts[id].Add(db.Events.AsNoTracking().LongCount());
                        Interlocked.Increment(ref reads[id]);
                    }
                }
                catch (Exception e) { errors.Add(e); }
            }));
        }
        threads.Add(new Thread(() =>
        {
            try
            {
                using var db = _db.NewContext();
                barrier.SignalAndWait();
                for (var i = 0; i < Events; i++)
                {
                    db.Events.Add(TestDb.NewEvent($"race-{i}", "cam-01", T0.AddSeconds(i)));
                    db.SaveChanges();
                    db.ChangeTracker.Clear();
                }
            }
            catch (Exception e) { errors.Add(e); }
            finally { Volatile.Write(ref writerDone, true); }
        }));
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());

        Assert.Empty(errors.Select(e => e.ToString()));
        using var check = _db.OpenRaw();
        Assert.Equal(Events, TestDb.Scalar<int>(check, "SELECT COUNT(*) FROM events"));

        // Evidence that the reads really overlapped the writes: each reader saw the count change
        // many times, so it was reading mid-write, not before or after.
        output.WriteLine($"reads per reader: {string.Join(", ", reads)}; distinct counts seen per reader: {string.Join(", ", distinctCounts.Select(d => d.Count))}");
        Assert.All(distinctCounts, d => Assert.True(d.Count > 5, $"reader saw only {d.Count} distinct counts; the threads did not overlap"));
    }

    [Fact]
    public void WAL_does_not_serialise_writers_so_the_busy_timeout_is_what_saves_the_second_writer()
    {
        SeedCamera();
        const string Insert = "INSERT INTO events(event_id,camera_id,module_id_version,class,ts_utc,confidence,schema_version,received_at) " +
                              "VALUES('{0}','cam-01','m@1','person','2026-12-08T04:00:00.000000Z',0.5,1,'2026-12-08T04:00:00.000000Z')";

        // Without a timeout: writer A holds the write lock, writer B fails at once.
        using (var a = _db.OpenRaw(0))
        {
            TestDb.Exec(a, "BEGIN IMMEDIATE");
            using var b = _db.OpenRaw(0);
            var ex = Assert.Throws<SqliteException>(() => TestDb.Exec(b, string.Format(Insert, "b0")));
            Assert.Equal("SQLite Error 5: 'database is locked'.", ex.Message);
            TestDb.Exec(a, "ROLLBACK");
        }

        // With the service timeout: A releases after 400 ms, B waits for it and succeeds.
        using var a2 = _db.OpenRaw();
        TestDb.Exec(a2, "BEGIN IMMEDIATE");
        var release = Task.Run(() => { Thread.Sleep(400); TestDb.Exec(a2, "COMMIT"); });
        using var b2 = _db.OpenRaw();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        TestDb.Exec(b2, string.Format(Insert, "b1"));
        sw.Stop();
        release.Wait();
        output.WriteLine($"second writer waited {sw.ElapsedMilliseconds} ms for the first");
        Assert.True(sw.ElapsedMilliseconds >= 300, "writer B did not wait, so the test did not exercise the busy timeout");
    }

    [Fact]
    public void Four_concurrent_writers_lose_no_event_and_never_throw()
    {
        SeedCamera();
        const int Writers = 4, Each = 500;
        var errors = new System.Collections.Concurrent.ConcurrentBag<Exception>();
        using var barrier = new Barrier(Writers);
        var threads = Enumerable.Range(0, Writers).Select(w => new Thread(() =>
        {
            try
            {
                using var db = _db.NewContext();
                barrier.SignalAndWait();
                for (var i = 0; i < Each; i++)
                {
                    db.Events.Add(TestDb.NewEvent($"w{w}-{i}", "cam-01", T0.AddSeconds(i)));
                    db.SaveChanges();
                    db.ChangeTracker.Clear();
                }
            }
            catch (Exception e) { errors.Add(e); }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.Empty(errors.Select(e => e.ToString()));
        using var check = _db.OpenRaw();
        Assert.Equal(Writers * Each, TestDb.Scalar<int>(check, "SELECT COUNT(*) FROM events"));
    }
}
