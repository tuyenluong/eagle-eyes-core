using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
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

/// <summary>PROPOSAL scheme: TLS only, one bearer key per AI server, fail closed.</summary>
public sealed class WebhookAuthTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-webhookauth-");
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication? _app;
    private HttpClient? _http;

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
        _http?.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private async Task StartAsync(bool allowHttp, params (string Id, string Key)[] servers)
    {
        var port = PlaybackEndpointTests.FreePort();
        var args = new List<string>
        {
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={Path.Combine(_temp.FullName, "vms.db")}",
            "--EventWebhook:Enabled=true",
            $"--EventWebhook:AllowInsecureHttp={allowHttp}",
            "--EventBus:Host=127.0.0.1",
            $"--EventBus:Port={PlaybackEndpointTests.FreePort()}",
            "--EventBus:UseTls=false",
        };
        args.AddRange(servers.Select(s => $"--EventWebhook:Servers:{s.Id}:KeyHash={WebhookAuth.HashKey(s.Key)}"));
        _app = EagleEyesHost.Build([.. args]);
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    private static string Body(string id) => JsonFormatter.Default.Format(new AiEvent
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
    });

    private async Task<HttpResponseMessage> Post(string id, string? key)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/events/webhook")
        {
            Content = new StringContent(Body(id), Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return await _http!.SendAsync(req, Ct);
    }

    private async Task<int> Rows()
    {
        await using var db = new EagleEyesDbContext(_db);
        return await db.Events.CountAsync(Ct);
    }

    private EventCounters Counters => _app!.Services.GetRequiredService<EventCounters>();

    [Fact]
    public async Task No_authorization_header_is_401_nothing_stored_and_counted()
    {
        await StartAsync(true, ("ai-a", NewKey()));
        using var r = await Post("auth-none", null);

        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal(0, await Rows());
        Assert.Equal(1, Counters.Unauthenticated);
    }

    [Fact]
    public async Task A_wrong_key_is_401_and_nothing_is_stored()
    {
        await StartAsync(true, ("ai-a", NewKey()));
        using var r = await Post("auth-wrong", NewKey());

        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal(0, await Rows());
        Assert.Equal(1, Counters.Unauthenticated);
    }

    [Fact]
    public async Task The_key_of_a_configured_server_is_accepted()
    {
        var key = NewKey();
        await StartAsync(true, ("ai-a", key));
        using var r = await Post("auth-ok", key);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(1, await Rows());
        Assert.Equal(0, Counters.Unauthenticated);
    }

    [Fact]
    public async Task Two_servers_each_with_their_own_key_are_both_accepted()
    {
        var a = NewKey();
        var b = NewKey();
        await StartAsync(true, ("ai-a", a), ("ai-b", b));
        using var ra = await Post("auth-a", a);
        using var rb = await Post("auth-b", b);

        Assert.Equal(HttpStatusCode.OK, ra.StatusCode);
        Assert.Equal(HttpStatusCode.OK, rb.StatusCode);
        Assert.Equal(2, await Rows());
    }

    [Fact]
    public async Task Plain_http_is_refused_when_insecure_http_is_not_allowed_and_counted()
    {
        var key = NewKey();
        await StartAsync(false, ("ai-a", key));
        using var r = await Post("auth-http", key);

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Equal(0, await Rows());
        Assert.Equal(1, Counters.InsecureRefused);
    }

    [Fact]
    public async Task Enabled_with_no_servers_refuses_everything()
    {
        await StartAsync(true);
        using var r = await Post("auth-empty", NewKey());

        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Equal(0, await Rows());
        Assert.Equal(1, Counters.Unauthenticated);
    }
}
