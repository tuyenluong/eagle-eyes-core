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
        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={dbPath}",
            "--EventWebhook:Enabled=true",
        ]);
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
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
}
