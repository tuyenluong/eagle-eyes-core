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

namespace EagleEyes.Service.Tests;

/// <summary>
/// The webhook's proposed status mapping beyond 200/400: 409, 422, 503, 413, and the off-by-default
/// route. Each runs on a real host over real HTTP with a real SQLite file. No broker is started: a
/// failed republish is logged and never changes the answer.
/// </summary>
public sealed class WebhookStatusCodeTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-webhook-status-");
    private readonly string _key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private readonly List<WebApplication> _apps = [];
    private readonly List<HttpClient> _clients = [];

    public async ValueTask InitializeAsync()
    {
        var dbPath = Path.Combine(_temp.FullName, "vms.db");
        _db = EagleEyesDb.Options(dbPath);
        await using var db = new EagleEyesDbContext(_db);
        await db.Database.MigrateAsync(Ct);
        db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
        db.Cameras.Add(new Data.Camera { CameraId = Cam, SiteId = "site-test", Name = Cam, CreatedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var c in _clients)
        {
            c.Dispose();
        }

        foreach (var a in _apps)
        {
            await a.DisposeAsync();
        }

        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    private async Task<HttpClient> StartAsync(bool? enabled)
    {
        var port = PlaybackEndpointTests.FreePort();
        var args = new List<string>
        {
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={Path.Combine(_temp.FullName, "vms.db")}",
            "--EventWebhook:AllowInsecureHttp=true",
            $"--EventWebhook:Servers:ai-test:KeyHash={WebhookAuth.HashKey(_key)}",
            "--EventBus:Host=127.0.0.1",
            $"--EventBus:Port={PlaybackEndpointTests.FreePort()}",
            "--EventBus:UseTls=false",
        };
        if (enabled is not null)
        {
            args.Add($"--EventWebhook:Enabled={(enabled.Value ? "true" : "false")}");
        }

        var app = EagleEyesHost.Build([.. args]);
        _apps.Add(app);
        await app.StartAsync(Ct);
        var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _key);
        _clients.Add(http);
        return http;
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

    private static Task<HttpResponseMessage> Post(HttpClient http, string body) =>
        http.PostAsync("/events/webhook", new StringContent(body, Encoding.UTF8, "application/json"), Ct);

    private async Task<int> RowCount()
    {
        await using var db = new EagleEyesDbContext(_db);
        return await db.Events.CountAsync(Ct);
    }

    [Fact]
    public async Task Same_event_id_with_different_content_is_409_and_the_stored_row_is_unchanged()
    {
        var http = await StartAsync(enabled: true);
        using var first = await Post(http, JsonFormatter.Default.Format(Valid("sc-409")));
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var changed = Valid("sc-409");
        changed.Class = "vehicle";
        changed.Confidence = 0.2;
        using var second = await Post(http, JsonFormatter.Default.Format(changed));

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        await using var db = new EagleEyesDbContext(_db);
        var row = await db.Events.AsNoTracking().SingleAsync(e => e.EventId == "sc-409", Ct);
        Assert.Equal("person", row.EventClass);
        Assert.Equal(0.9, row.Confidence);
        Assert.Equal(1, await RowCount());
    }

    [Fact]
    public async Task An_event_for_a_camera_the_store_does_not_hold_is_422_and_nothing_is_stored()
    {
        // The store's refusal is a real foreign-key failure on camera_id; no fake is needed.
        var http = await StartAsync(enabled: true);
        var ev = Valid("sc-422");
        ev.CameraId = "no-such-camera";
        using var r = await Post(http, JsonFormatter.Default.Format(ev));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal(0, await RowCount());
    }

    [Fact]
    public async Task A_store_that_fails_is_never_answered_2xx_and_stores_nothing()
    {
        var http = await StartAsync(enabled: true);
        await using (var db = new EagleEyesDbContext(_db))
        {
            // The write then fails with "no such table", which the store files as a retryable failure.
            await db.Database.ExecuteSqlRawAsync("DROP TABLE events", Ct);
        }

        using var r = await Post(http, JsonFormatter.Default.Format(Valid("sc-503")));

        Assert.False(r.IsSuccessStatusCode, $"got {(int)r.StatusCode}");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
    }

    [Fact]
    public async Task A_body_over_64_KB_is_413_and_nothing_is_stored()
    {
        var http = await StartAsync(enabled: true);
        var ev = Valid("sc-413");
        ev.ModuleIdVersion = new string('x', 70 * 1024);
        var body = JsonFormatter.Default.Format(ev);
        Assert.True(body.Length > 64 * 1024);

        using var r = await Post(http, body);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
        Assert.Equal(0, await RowCount());
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task With_the_flag_unset_or_false_the_route_is_not_mapped_404_and_nothing_is_stored(bool? enabled)
    {
        var http = await StartAsync(enabled);
        using var r = await Post(http, JsonFormatter.Default.Format(Valid("sc-off")));

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal(0, await RowCount());
    }
}
