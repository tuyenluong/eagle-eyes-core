using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using EagleEyes.Service.Events;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests;

/// <summary>
/// VmsService.StreamEvents over a real gRPC client against the real host and a real SQLite file:
/// live delivery, cursor catch-up on reconnect, the replay/live hand-over, the schema check and the
/// slow-subscriber cut-off. See "Event stream catch-up" in backend/EagleEyes.Contracts/Protos/README.md.
/// </summary>
public sealed class EventStreamTests : IAsyncLifetime
{
    private const string TestCamera = "cam-1";
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(10);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string _dir = null!;
    private WebApplication _app = null!;
    private GrpcChannel _channel = null!;
    private VmsService.VmsServiceClient _client = null!;
    private EventIngestor _ingestor = null!;
    private EventBroadcaster _broadcaster = null!;
    private int _seq;

    public async ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-stream-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "vms.db");
        await using (var db = new EagleEyesDbContext(EagleEyesDb.Options(dbPath)))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Data.Camera { CameraId = TestCamera, SiteId = "site-test", Name = TestCamera, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        // Plaintext HTTP/2 (gRPC) and HTTP/1.1 (health) cannot share one port, hence two endpoints.
        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            "--MediaServer:ReconcileEnabled=false",
            "--EventBus:Enabled=false",
            $"--EventBus:DatabasePath={dbPath}",
            "--EventStream:SubscriberBuffer=4",
        ]);
        await _app.StartAsync(Ct);
        var grpcUrl = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _channel = GrpcChannel.ForAddress(grpcUrl);
        _client = new VmsService.VmsServiceClient(_channel);
        _ingestor = _app.Services.GetRequiredService<EventIngestor>();
        _broadcaster = _app.Services.GetRequiredService<EventBroadcaster>();
    }

    public async ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
            // A temp directory left behind is not a test failure.
        }
    }

    private AiEvent NewEvent(DateTimeOffset? frameTime = null, string clipRef = "") => new()
    {
        SchemaVersion = EventSchema.CurrentVersion,
        EventId = $"ev-{Interlocked.Increment(ref _seq):D5}",
        CameraId = TestCamera,
        ModuleIdVersion = "fake-detector@0.0.1",
        Class = "person",
        TsUtc = Timestamp.FromDateTimeOffset(frameTime ?? new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero).AddSeconds(_seq)),
        Confidence = 0.9,
        ClipRef = clipRef,
    };

    private async Task<List<AiEvent>> IngestAsync(int count, Func<AiEvent>? make = null)
    {
        var list = new List<AiEvent>();
        for (var i = 0; i < count; i++)
        {
            var e = (make ?? (() => NewEvent()))();
            Assert.Equal(EventOutcome.Stored, await _ingestor.IngestAsync(e, Ct));
            list.Add(e);
        }

        return list;
    }

    /// <summary>Opens the stream and waits until the server has subscribed to the live feed.</summary>
    private async Task<AsyncServerStreamingCall<StreamedEvent>> OpenAsync(ulong resumeAfter, CancellationToken ct)
    {
        var call = _client.StreamEvents(
            new StreamEventsRequest { SchemaVersion = EventSchema.CurrentVersion, ResumeAfter = resumeAfter },
            cancellationToken: ct);
        await call.ResponseHeadersAsync.WaitAsync(ReadTimeout, Ct);
        return call;
    }

    private static async Task<List<StreamedEvent>> ReadAsync(AsyncServerStreamingCall<StreamedEvent> call, int count)
    {
        var got = new List<StreamedEvent>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(ReadTimeout);
        while (got.Count < count)
        {
            Assert.True(await call.ResponseStream.MoveNext(timeout.Token), $"stream ended after {got.Count} of {count} events");
            got.Add(call.ResponseStream.Current);
        }

        return got;
    }

    /// <summary>Asserts that nothing more arrives within a short quiet period.</summary>
    private static async Task AssertNothingMoreAsync(AsyncServerStreamingCall<StreamedEvent> call)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        quiet.CancelAfter(TimeSpan.FromMilliseconds(300));
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(quiet.Token));
        Assert.Equal(StatusCode.Cancelled, ex.StatusCode);
    }

    private static void AssertStrictlyIncreasing(IEnumerable<StreamedEvent> items)
    {
        ulong prev = 0;
        foreach (var item in items)
        {
            Assert.True(item.Cursor > prev, $"cursor {item.Cursor} did not increase past {prev}");
            prev = item.Cursor;
        }
    }

    [Fact]
    public async Task Live_stream_delivers_ingested_events_in_order_with_increasing_cursors()
    {
        using var call = await OpenAsync(0, Ct);

        var sent = await IngestAsync(3);
        var got = await ReadAsync(call, 3);

        Assert.Equal(sent.Select(e => e.EventId), got.Select(g => g.Event.EventId));
        Assert.Equal(sent, got.Select(g => g.Event));
        AssertStrictlyIncreasing(got);
    }

    [Fact]
    public async Task Reconnect_with_last_cursor_gets_exactly_the_missed_events()
    {
        List<StreamedEvent> first;
        using (var call = await OpenAsync(0, Ct))
        {
            await IngestAsync(3);
            first = await ReadAsync(call, 3);
        } // disconnect

        var missed = await IngestAsync(4);

        using var again = await OpenAsync(first[^1].Cursor, Ct);
        var got = await ReadAsync(again, 4);

        Assert.Equal(missed.Select(e => e.EventId), got.Select(g => g.Event.EventId));
        Assert.Empty(got.Select(g => g.Event.EventId).Intersect(first.Select(f => f.Event.EventId)));
        AssertStrictlyIncreasing(first.Concat(got));
        await AssertNothingMoreAsync(again);
    }

    [Fact]
    public async Task Late_frame_time_event_ingested_while_away_is_delivered_on_reconnect()
    {
        var baseTime = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        StreamedEvent lastSeen;
        using (var call = await OpenAsync(0, Ct))
        {
            await IngestAsync(1, () => NewEvent(baseTime));
            await IngestAsync(1, () => NewEvent(baseTime.AddSeconds(10)));
            lastSeen = (await ReadAsync(call, 2))[^1];
        }

        // Frame time an hour EARLIER than anything the client has; it arrived late. A "since the last
        // ts_utc I saw" resume would skip it. The cursor does not.
        var late = (await IngestAsync(1, () => NewEvent(baseTime.AddHours(-1))))[0];

        using var again = await OpenAsync(lastSeen.Cursor, Ct);
        var got = await ReadAsync(again, 1);

        Assert.Equal(late.EventId, got[0].Event.EventId);
        Assert.True(got[0].Event.TsUtc.ToDateTimeOffset() < lastSeen.Event.TsUtc.ToDateTimeOffset());
        await AssertNothingMoreAsync(again);
    }

    [Fact]
    public async Task Events_ingested_during_replay_are_delivered_exactly_once()
    {
        // Big enough to span several replay pages, and big enough on the wire that the server is
        // stalled by flow control inside the replay while the client is not reading yet.
        var clip = new string('c', 2048);
        var anchor = await IngestAsync(1);
        await using (var db = new EagleEyesDbContext(EagleEyesDb.Options(Path.Combine(_dir, "vms.db"))))
        {
            Assert.Equal(1, await db.Events.CountAsync(Ct));
        }

        var backlog = await IngestAsync(VmsGrpcService.ReplayPageSize * 2 + 100, () => NewEvent(clipRef: clip));
        var anchorCursor = 1UL; // the first row of a fresh AUTOINCREMENT table

        using var call = await OpenAsync(anchorCursor, Ct);

        // Subscribed (headers are out) and replay under way: these land in the live buffer AND, being
        // committed before the later replay pages are read, in the replay too.
        var duringReplay = await IngestAsync(3);

        var expected = backlog.Concat(duringReplay).Select(e => e.EventId).ToList();
        var got = await ReadAsync(call, expected.Count);

        Assert.Equal(expected, got.Select(g => g.Event.EventId));
        AssertStrictlyIncreasing(got);
        await AssertNothingMoreAsync(call);
        Assert.DoesNotContain(anchor[0].EventId, got.Select(g => g.Event.EventId));
    }

    [Fact]
    public async Task Unknown_schema_version_is_refused_before_any_event()
    {
        await IngestAsync(2);
        using var call = _client.StreamEvents(
            new StreamEventsRequest { SchemaVersion = 99, ResumeAfter = 0 },
            cancellationToken: Ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(ReadTimeout);
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(timeout.Token));

        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
        Assert.Contains("schema_version 99", ex.Status.Detail);
        Assert.Contains($"{EventSchema.CurrentVersion}", ex.Status.Detail);

        // Also refused with resume_after set, so a replay cannot leak events either.
        using var call2 = _client.StreamEvents(new StreamEventsRequest { SchemaVersion = 0, ResumeAfter = 1 }, cancellationToken: Ct);
        var ex2 = await Assert.ThrowsAsync<RpcException>(() => call2.ResponseStream.MoveNext(timeout.Token));
        Assert.Equal(StatusCode.FailedPrecondition, ex2.StatusCode);
    }

    [Fact]
    public async Task Subscriber_that_does_not_read_is_cut_off_without_blocking_ingestion_and_catches_up()
    {
        // The host runs with EventStream:SubscriberBuffer=4. The client does not read, so the server
        // stalls on HTTP/2 flow control and the live buffer fills.
        var clip = new string('x', 16 * 1024);
        using var call = await OpenAsync(0, Ct);
        Assert.Equal(1, _broadcaster.SubscriberCount);

        var ingested = new List<AiEvent>();
        var started = DateTime.UtcNow;
        while (_broadcaster.SubscriberCount > 0)
        {
            Assert.True(ingested.Count < 2000, "the subscriber was never cut off");
            using var perIngest = CancellationTokenSource.CreateLinkedTokenSource(Ct);
            perIngest.CancelAfter(TimeSpan.FromSeconds(5)); // ingestion must never wait on the subscriber
            var e = NewEvent(clipRef: clip);
            Assert.Equal(EventOutcome.Stored, await _ingestor.IngestAsync(e, perIngest.Token));
            ingested.Add(e);
        }

        // Ingestion keeps going after the cut-off.
        ingested.AddRange(await IngestAsync(5, () => NewEvent(clipRef: clip)));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(30));

        // The client now reads what was already on the wire, then the documented status.
        var received = new List<StreamedEvent>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(ReadTimeout);
        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
        {
            while (await call.ResponseStream.MoveNext(timeout.Token))
            {
                received.Add(call.ResponseStream.Current);
            }
        });
        Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
        Assert.Contains("resume_after", ex.Status.Detail);
        Assert.True(received.Count < ingested.Count);

        // Reconnecting with the last cursor it saw fills the hole from the store: no gap, no duplicate.
        Assert.NotEmpty(received);
        using var again = await OpenAsync(received[^1].Cursor, Ct);
        var rest = await ReadAsync(again, ingested.Count - received.Count);
        Assert.Equal(ingested.Select(e => e.EventId), received.Concat(rest).Select(r => r.Event.EventId));
        AssertStrictlyIncreasing(received.Concat(rest));
    }
}
