using System.Net;
using System.Text;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using EagleEyes.Service.Events;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MQTTnet;
using MQTTnet.Server;
using System.Collections.Concurrent;

namespace EagleEyes.Service.Tests;

/// <summary>The S9w webhook on a real host over real HTTP with a real SQLite file.</summary>
public sealed class WebhookEventEndpointTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-webhook-");
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private readonly string _key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private MqttServer _broker = null!;
    private IMqttClient _subscriber = null!;
    private readonly ConcurrentQueue<(string Topic, byte[] Payload)> _seen = new();

    public async ValueTask InitializeAsync()
    {
        var dbPath = Path.Combine(_temp.FullName, "vms.db");
        _db = EagleEyesDb.Options(dbPath);
        await using (var db = new EagleEyesDbContext(_db))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Data.Camera { CameraId = Cam, SiteId = "site-test", Name = Cam, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var port = PlaybackEndpointTests.FreePort();
        var mqttPort = PlaybackEndpointTests.FreePort();
        _broker = new MqttServerFactory().CreateMqttServer(
            new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(mqttPort).Build());
        await _broker.StartAsync();
        _subscriber = new MqttClientFactory().CreateMqttClient();
        _subscriber.ApplicationMessageReceivedAsync += e =>
        {
            _seen.Enqueue((e.ApplicationMessage.Topic, System.Buffers.BuffersExtensions.ToArray(e.ApplicationMessage.Payload)));
            return Task.CompletedTask;
        };
        await _subscriber.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", mqttPort).Build(), Ct);
        await _subscriber.SubscribeAsync("eagleeyes/events/+", cancellationToken: Ct);
        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={dbPath}",
            "--EventWebhook:Enabled=true",
            "--EventWebhook:AllowInsecureHttp=true",
            $"--EventWebhook:Servers:ai-test:KeyHash={WebhookAuth.HashKey(_key)}",
            // Plaintext loopback broker with no accounts, for the test only. The consumer stays off.
            "--EventBus:Host=127.0.0.1",
            $"--EventBus:Port={mqttPort}",
            "--EventBus:UseTls=false",
        ]);
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        _http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _key);
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        _subscriber.Dispose();
        await _broker.StopAsync();
        _broker.Dispose();
        await _app.DisposeAsync();
        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    private static AiEvent Valid(string id) => new()
    {
        SchemaVersion = EventSchema.CurrentVersion,
        EventId = id,
        CameraId = Cam,
        ModuleIdVersion = "fake-detector@0.0.1",
        Class = "person",
        TsUtc = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero)),
        Pts = Duration.FromTimeSpan(TimeSpan.FromSeconds(12)),
        Confidence = 0.9,
        Bbox = new BoundingBox { Left = 0.1, Top = 0.1, Right = 0.4, Bottom = 0.5 },
    };

    private Task<HttpResponseMessage> Post(string body) =>
        _http.PostAsync("/events/webhook", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

    private async Task<int> Count(string id)
    {
        await using var db = new EagleEyesDbContext(_db);
        return await db.Events.CountAsync(e => e.EventId == id, Ct);
    }

    [Fact]
    public async Task A_valid_event_is_answered_2xx_only_with_the_row_already_committed()
    {
        var json = JsonFormatter.Default.Format(Valid("wh-one"));
        using var r = await Post(json);

        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(Ct));
        // Read through a separate connection straight after the response: the row must already be there.
        Assert.Equal(1, await Count("wh-one"));
    }

    [Fact]
    public async Task The_same_event_id_posted_five_times_yields_one_row()
    {
        var json = JsonFormatter.Default.Format(Valid("wh-five"));
        for (var i = 0; i < 5; i++)
        {
            using var r = await Post(json);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        Assert.Equal(1, await Count("wh-five"));
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("{\"event_id\": 12, \"camera_id\": [}")]
    [InlineData("{}")]
    public async Task A_malformed_body_is_refused_4xx_and_nothing_is_stored(string body)
    {
        using var r = await Post(body);

        Assert.InRange((int)r.StatusCode, 400, 499);
        await using var db = new EagleEyesDbContext(_db);
        Assert.Equal(0, await db.Events.CountAsync(Ct));
    }

    private async Task<int> SeenCount(string id, int atLeast)
    {
        for (var i = 0; i < 50 && _seen.Count(m => m.Payload.Length > 0 && Encoding.UTF8.GetString(m.Payload).Contains(id)) < atLeast; i++)
        {
            await Task.Delay(100, Ct);
        }

        return _seen.Count(m => Encoding.UTF8.GetString(m.Payload).Contains($"\"{id}\""));
    }

    [Fact]
    public async Task A_stored_webhook_event_is_republished_on_the_bus_with_the_same_event_id()
    {
        using var r = await Post(JsonFormatter.Default.Format(Valid("wh-bus")));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        Assert.Equal(1, await SeenCount("wh-bus", 1));
        var msg = _seen.Single(m => Encoding.UTF8.GetString(m.Payload).Contains("\"wh-bus\""));
        Assert.Equal($"eagleeyes/events/{Cam}", msg.Topic);
        Assert.True(AiEventPayloadCodec.TryRead(msg.Payload, out var back, out var error), error);
        Assert.Equal("wh-bus", back!.EventId);
        Assert.Equal(Valid("wh-bus"), back);
    }

    [Fact]
    public async Task A_duplicate_post_is_not_republished_a_second_time()
    {
        var json = JsonFormatter.Default.Format(Valid("wh-dup"));
        for (var i = 0; i < 3; i++)
        {
            using var r = await Post(json);
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        }

        Assert.Equal(1, await SeenCount("wh-dup", 1));
        await Task.Delay(500, Ct);
        Assert.Equal(1, await SeenCount("wh-dup", 1));
    }

    [Fact]
    public async Task A_rejected_event_is_not_republished_and_a_dead_broker_does_not_turn_a_stored_event_into_an_error()
    {
        var bad = Valid("wh-bad");
        bad.CameraId = "no-such-camera";
        using var refused = await Post(JsonFormatter.Default.Format(bad));
        Assert.False(refused.IsSuccessStatusCode);
        await Task.Delay(300, Ct);
        Assert.Equal(0, _seen.Count(m => Encoding.UTF8.GetString(m.Payload).Contains("wh-bad")));

        await _broker.StopAsync();
        using var r = await Post(JsonFormatter.Default.Format(Valid("wh-down")));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(1, await Count("wh-down"));
    }
}
