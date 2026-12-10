using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Events;
using FakeAiPublisher;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests;

/// <summary>
/// The AI event consumer: idempotency against the real unique index, malformed payloads from the
/// real publisher, the counters, and the adapter boundary.
/// </summary>
public sealed class EventConsumerTests
{
    private const string TestCamera = "cam-1";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "EagleEyes.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Could not find the repository root.");
    }

    /// <summary>A migrated, seeded database in a temp directory, opened only through EagleEyesDb.Options.</summary>
    private sealed class TempDb : IAsyncDisposable
    {
        private readonly string _dir;

        private TempDb(string dir, DbContextOptions<EagleEyesDbContext> options)
        {
            _dir = dir;
            Options = options;
        }

        public DbContextOptions<EagleEyesDbContext> Options { get; }

        public static async Task<TempDb> CreateAsync(params string[] cameras)
        {
            var dir = Path.Combine(Path.GetTempPath(), "eagleeyes-events-" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            var options = EagleEyesDb.Options(Path.Combine(dir, "vms.db"));
            await using var db = new EagleEyesDbContext(options);
            await db.Database.MigrateAsync();
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            foreach (var cam in cameras.Length == 0 ? [TestCamera] : cameras)
            {
                db.Cameras.Add(new Data.Camera { CameraId = cam, SiteId = "site-test", Name = cam, CreatedAt = DateTimeOffset.UtcNow });
            }

            await db.SaveChangesAsync();
            return new TempDb(dir, options);
        }

        public async Task<int> CountAsync(string eventId)
        {
            await using var db = new EagleEyesDbContext(Options);
            return await db.Events.CountAsync(e => e.EventId == eventId);
        }

        public async Task<Data.Event?> OneAsync(string eventId)
        {
            await using var db = new EagleEyesDbContext(Options);
            return await db.Events.AsNoTracking().FirstOrDefaultAsync(e => e.EventId == eventId);
        }

        public async Task<int> TotalAsync()
        {
            await using var db = new EagleEyesDbContext(Options);
            return await db.Events.CountAsync();
        }

        public ValueTask DisposeAsync()
        {
            try
            {
                Directory.Delete(_dir, true);
            }
            catch (IOException)
            {
                // A temp directory left behind is not a test failure.
            }

            return ValueTask.CompletedTask;
        }
    }

    private static EventIngestor IngestorFor(TempDb db, out EventCounters counters)
    {
        counters = new EventCounters();
        var store = new EventStore(db.Options, NullLogger<EventStore>.Instance);
        return new EventIngestor(store, counters, NullLogger<EventIngestor>.Instance);
    }

    private static AiEvent Valid(string eventId, double confidence = 0.9) => new()
    {
        SchemaVersion = EventSchema.CurrentVersion,
        EventId = eventId,
        CameraId = TestCamera,
        ModuleIdVersion = "fake-detector@0.0.1",
        Class = "person",
        TsUtc = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero)),
        Pts = Duration.FromTimeSpan(TimeSpan.FromSeconds(12)),
        Confidence = confidence,
        Bbox = new BoundingBox { Left = 0.1, Top = 0.1, Right = 0.4, Bottom = 0.5 },
    };

    // ---------------------------------------------------------------- idempotency

    [Fact]
    public async Task Same_event_id_five_times_produces_one_row()
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out var counters);

        var outcomes = new List<EventOutcome>();
        for (var i = 0; i < 5; i++)
        {
            outcomes.Add(await ingestor.IngestAsync(Valid("replayed-id"), Ct));
        }

        Assert.Equal(1, await db.CountAsync("replayed-id"));
        Assert.Equal(EventOutcome.Stored, outcomes[0]);
        Assert.All(outcomes.Skip(1), o => Assert.Equal(EventOutcome.DuplicateIgnored, o));
        Assert.Equal(1, counters.Count(EventOutcome.Stored));
        Assert.Equal(4, counters.Count(EventOutcome.DuplicateIgnored));
    }

    [Fact]
    public async Task Concurrent_deliveries_of_one_event_id_still_produce_one_row()
    {
        // Eight writers at once: a check-then-insert consumer passes its own lookup in every task
        // and inserts eight rows. Only the unique index makes this come out at one.
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out var counters);

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => ingestor.IngestAsync(Valid("raced-id"), Ct), Ct))
            .ToArray();
        var outcomes = await Task.WhenAll(tasks);

        Assert.Equal(1, await db.CountAsync("raced-id"));
        Assert.Equal(1, outcomes.Count(o => o == EventOutcome.Stored));
        Assert.Equal(7, outcomes.Count(o => o == EventOutcome.DuplicateIgnored));
        Assert.Equal(0, counters.Count(EventOutcome.StoreFailed));
    }

    [Fact]
    public async Task Store_reports_the_duplicate_through_the_unique_index_not_a_prior_lookup()
    {
        // Proof that the store does not look first: a row inserted behind its back, by another
        // context on the same file, is still refused by the index rather than found by a check.
        await using var db = await TempDb.CreateAsync();
        var store = new EventStore(db.Options, NullLogger<EventStore>.Instance);
        await using (var side = new EagleEyesDbContext(db.Options))
        {
            side.Events.Add(new Data.Event
            {
                EventId = "inserted-behind-its-back",
                CameraId = TestCamera,
                ModuleIdVersion = "fake-detector@0.0.1",
                EventClass = "person",
                TsUtc = new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero),
                Confidence = 0.9,
                SchemaVersion = EventSchema.CurrentVersion,
                ReceivedAt = DateTimeOffset.UtcNow,
            });
            await side.SaveChangesAsync(Ct);
        }

        var result = await store.StoreAsync(Valid("inserted-behind-its-back"), DateTimeOffset.UtcNow, Ct);

        Assert.Equal(EventOutcome.DuplicateConflict, result.Outcome);
        Assert.Contains("stream offset", result.Detail); // the side-inserted row has no pts
        Assert.Equal(1, await db.CountAsync("inserted-behind-its-back"));
    }

    [Fact]
    public async Task Duplicate_id_with_different_content_keeps_the_first_row_and_is_counted()
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out var counters);

        Assert.Equal(EventOutcome.Stored, await ingestor.IngestAsync(Valid("contested-id", 0.9), Ct));
        var second = await ingestor.IngestAsync(Valid("contested-id", 0.1), Ct);

        Assert.Equal(EventOutcome.DuplicateConflict, second);
        Assert.Equal(1, counters.Count(EventOutcome.DuplicateConflict));
        var stored = await db.OneAsync("contested-id");
        Assert.Equal(0.9, stored!.Confidence); // first write wins
    }

    [Fact]
    public async Task Out_of_order_events_are_all_stored_because_frame_time_is_in_the_event()
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out var counters);

        var late = Valid("late-one");
        late.TsUtc = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 8, 3, 0, 0, TimeSpan.Zero));
        var early = Valid("early-one");
        early.TsUtc = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 8, 5, 0, 0, TimeSpan.Zero));

        Assert.Equal(EventOutcome.Stored, await ingestor.IngestAsync(early, Ct));
        Assert.Equal(EventOutcome.Stored, await ingestor.IngestAsync(late, Ct));

        Assert.Equal(2, counters.Count(EventOutcome.Stored));
        Assert.Equal(2, await db.TotalAsync());
    }

    [Fact]
    public async Task An_event_for_an_unknown_camera_is_refused_and_counted_not_stored()
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out var counters);

        var orphan = Valid("orphan-id");
        orphan.CameraId = "cam-that-does-not-exist";

        Assert.Equal(EventOutcome.StoreRefused, await ingestor.IngestAsync(orphan, Ct));
        Assert.Equal(1, counters.Count(EventOutcome.StoreRefused));
        Assert.Equal(0, await db.TotalAsync());
    }

    // ---------------------------------------------------------------- malformed input

    private static IEnumerable<Outgoing> Publisher(string scenario) =>
        new EventGenerator(new PublisherOptions { Cameras = [TestCamera], Seed = 7 })
            .Run(Scenario.Load(scenario, Path.Combine(RepoRoot(), "tools", "FakeAiPublisher", "scenarios")));

    [Theory]
    [InlineData("malformed")]
    [InlineData("missing-pts")]
    [InlineData("confidence-out-of-range")]
    public async Task The_publishers_bad_scenarios_are_rejected_counted_and_the_consumer_keeps_going(string scenario)
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out var counters);
        var expectedValid = 0;
        var expectedBad = 0;

        foreach (var message in Publisher(scenario))
        {
            counters.Delivered();
            if (AiEventPayloadCodec.TryRead(message.Payload, out var aiEvent, out var error))
            {
                await ingestor.IngestAsync(aiEvent, Ct);
            }
            else
            {
                counters.Record(EventOutcome.Unparseable);
                Assert.NotNull(error); // the log line has a reason to print
            }

            if (message.Expected == Expectation.Valid)
            {
                expectedValid++;
            }
            else
            {
                expectedBad++;
            }
        }

        // The publisher knows what it sent; every bad message it sent is accounted for, and nothing
        // it sent as valid was lost. (missing-pts sends nothing bad at all: an absent pts is a
        // legitimate gap, which is itself worth proving.)
        Assert.Equal(expectedBad, counters.Count(EventOutcome.Unparseable) + counters.Count(EventOutcome.Rejected));
        Assert.Equal(expectedValid, counters.Count(EventOutcome.Stored) + counters.Count(EventOutcome.DuplicateIgnored));

        // Still processing after all of it: one more good event lands.
        Assert.Equal(EventOutcome.Stored, await ingestor.IngestAsync(Valid("after-the-bad-batch"), Ct));
        Assert.Equal(1, await db.CountAsync("after-the-bad-batch"));
    }

    [Fact]
    public void Bytes_that_are_not_our_payload_do_not_throw_and_say_why()
    {
        Assert.False(AiEventPayloadCodec.TryRead(new byte[] { 0x00, 0xFF, 0x01 }, out var e1, out var why1));
        Assert.Null(e1);
        Assert.NotNull(why1);
        Assert.False(AiEventPayloadCodec.TryRead([], out _, out var why2));
        Assert.NotNull(why2);
        Assert.False(AiEventPayloadCodec.TryRead("{\"not\": "u8, out _, out var why3));
        Assert.NotNull(why3);
        // A log excerpt of untrusted bytes is printable and bounded.
        Assert.DoesNotContain('\n', AiEventPayloadCodec.Excerpt("a\nb"u8));
    }

    [Fact]
    public async Task A_valid_payload_from_the_publisher_stores_with_every_field_mapped()
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out _);
        var message = Publisher("valid-steady").First(m => m.Expected == Expectation.Valid);

        Assert.True(AiEventPayloadCodec.TryRead(message.Payload, out var aiEvent, out _));
        Assert.Equal(EventOutcome.Stored, await ingestor.IngestAsync(aiEvent, Ct));

        var row = await db.OneAsync(aiEvent!.EventId);
        Assert.NotNull(row);
        Assert.Equal(aiEvent.CameraId, row!.CameraId);
        Assert.Equal(aiEvent.ModuleIdVersion, row.ModuleIdVersion);
        Assert.Contains('@', row.ModuleIdVersion); // the '@' lives in the value, not the field name
        Assert.Equal(aiEvent.Class, row.EventClass);
        // D16: the column holds an instant to microseconds, while a protobuf Timestamp carries
        // nanoseconds and `ToDateTimeOffset()` hands back 100 ns ticks. So the row is the wire value
        // truncated, not the wire value itself. Asserting the exact truncated instant keeps this as
        // tight as before: on a Mac the two happen to be equal, on Windows the seventh digit is real.
        Assert.Equal(EagleEyesDbContext.ToStoredPrecision(aiEvent.TsUtc.ToDateTimeOffset()), row.TsUtc);
        Assert.Equal(aiEvent.Pts.ToTimeSpan().Ticks / 10, row.Pts);
        Assert.Equal(aiEvent.Confidence, row.Confidence);
        Assert.Equal(aiEvent.Bbox.Left, row.BboxLeft);
        Assert.Null(row.ClipRef); // an absent optional field is a recorded gap, not a default
    }

    [Fact]
    public async Task Missing_pts_stores_as_a_gap_rather_than_a_zero()
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out _);
        var withoutPts = Valid("no-pts-id");
        withoutPts.Pts = null;

        Assert.Equal(EventOutcome.Stored, await ingestor.IngestAsync(withoutPts, Ct));

        Assert.Null((await db.OneAsync("no-pts-id"))!.Pts);
    }

    // ---------------------------------------------------------------- the adapter boundary

    [Fact]
    public void The_providers_wire_names_appear_only_inside_the_adapter()
    {
        // Mechanical, not an assertion of intent: every .cs file in the service is scanned for the
        // wire field names and the topic layout, and only the adapter files may mention them.
        // The provider's vocabulary is the transport, the encoding and the wire field names.
        // "event_id" and "camera_id" are deliberately NOT in this list: they are our own column
        // names in the `events` table and the words the Integration Contract uses, so an operator
        // log line is entitled to say them. Everything below is wire-shape only.
        string[] wireNames =
        [
            "module_id_version", "ts_utc", "clip_ref", "zone_id", "rule_id", "schema_version",
            "eagleeyes/events", "MQTTnet", "JsonParser", "InvalidProtocolBuffer",
        ];
        string[] adapterFiles = ["MqttAiEventSource.cs", "AiEventPayloadCodec.cs", "EventBusOptions.cs", "WebhookRepublisher.cs"];

        var serviceDir = Path.Combine(RepoRoot(), "backend", "EagleEyes.Service");
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(serviceDir, "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") ||
                adapterFiles.Contains(Path.GetFileName(file)))
            {
                continue;
            }

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                // Prose in a doc comment that quotes the contract is not a leak; code is.
                var trimmed = line.TrimStart();
                if (trimmed.StartsWith("///", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
                {
                    continue;
                }

                foreach (var name in wireNames)
                {
                    if (line.Contains(name, StringComparison.Ordinal))
                    {
                        offenders.Add($"{Path.GetFileName(file)}:{i + 1} mentions '{name}'");
                    }
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "The provider's vocabulary must stop at the adapter, but it is used in: " + string.Join(", ", offenders));
    }

    [Fact]
    public void The_adapter_declares_the_seam_version_and_an_unknown_one_is_refused()
    {
        var source = new MqttAiEventSource(
            Options.Create(new EventBusOptions()),
            new EventCounters(),
            NullLogger<MqttAiEventSource>.Instance);

        Assert.Equal(IAiEventSource.CurrentVersion, source.Version.Value);
        SeamCompatibility.EnsureSupported(source, IAiEventSource.CurrentVersion);
        Assert.Throws<UnsupportedSeamVersionException>(
            () => SeamCompatibility.EnsureSupported(source, IAiEventSource.CurrentVersion + 1));
    }

    // ---------------------------------------------------------------- the counters are visible

    [Fact]
    public async Task Every_outcome_is_counted_and_readable()
    {
        await using var db = await TempDb.CreateAsync();
        var ingestor = IngestorFor(db, out var counters);

        counters.Delivered();
        await ingestor.IngestAsync(Valid("counted-1"), Ct);
        counters.Delivered();
        await ingestor.IngestAsync(Valid("counted-1"), Ct);
        counters.Delivered();
        await ingestor.IngestAsync(null, Ct);
        counters.Delivered();
        counters.Record(EventOutcome.Unparseable);

        var snapshot = counters.Snapshot();
        Assert.Equal(4, snapshot["received"]);
        Assert.Equal(1, snapshot["stored"]);
        Assert.Equal(1, snapshot["duplicate_ignored"]);
        Assert.Equal(1, snapshot["rejected_invalid"]);
        Assert.Equal(1, snapshot["unparseable"]);
        Assert.Equal(3, snapshot["not_stored"]);
        Assert.Contains("rejected_invalid=1", counters.ToString());
    }
}
