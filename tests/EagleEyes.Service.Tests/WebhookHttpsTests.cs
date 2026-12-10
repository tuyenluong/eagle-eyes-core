using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using EagleEyes.Service.Events;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests;

/// <summary>
/// The HTTPS-accepted path of <c>POST /events/webhook</c> over a real Kestrel TLS listener, with AllowInsecureHttp
/// left at its default (false). The certificate is generated in memory per test and never written to disk.
/// </summary>
public sealed class WebhookHttpsTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-webhookhttps-");
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication? _app;
    private HttpClient? _https;
    private HttpClient? _http;
    private X509Certificate2? _cert;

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
        _https?.Dispose();
        _http?.Dispose();
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _cert?.Dispose();
        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    private static string NewKey() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

    private static X509Certificate2 NewSelfSignedCert()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        var created = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // A PFX round trip is what SslStream needs on Windows. Windows SChannel cannot serve TLS from an ephemeral
        // key and macOS does not support EphemeralKeySet, so the flag is used only on Linux. Nothing is written to
        // a file by this code; the Windows key container is removed when the certificate is disposed.
        var pfx = created.Export(X509ContentType.Pfx, "mem");
        created.Dispose();
        return X509CertificateLoader.LoadPkcs12(pfx, "mem", OperatingSystem.IsLinux() ? X509KeyStorageFlags.EphemeralKeySet : X509KeyStorageFlags.DefaultKeySet);
    }

    private async Task<(int HttpsPort, int HttpPort)> StartAsync(string key)
    {
        _cert = NewSelfSignedCert();
        var cert = _cert;
        var httpsPort = PlaybackEndpointTests.FreePort();
        var httpPort = PlaybackEndpointTests.FreePort();
        string[] args =
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{httpPort}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={Path.Combine(_temp.FullName, "vms.db")}",
            "--EventWebhook:Enabled=true",
            $"--EventWebhook:Servers:ai-a:KeyHash={WebhookAuth.HashKey(key)}",
            "--EventBus:Host=127.0.0.1",
            $"--EventBus:Port={PlaybackEndpointTests.FreePort()}",
            "--EventBus:UseTls=false",
        ];
        _app = EagleEyesHost.Build(args, s => s.Configure<KestrelServerOptions>(o =>
            o.Listen(IPAddress.Loopback, httpsPort, lo => lo.UseHttps(cert))));
        await _app.StartAsync(Ct);

        var expected = cert.Thumbprint;
        var handler = new HttpClientHandler
        {
            // Trust exactly this certificate: no chain trust, no accept-all.
            ServerCertificateCustomValidationCallback = (_, presented, _, _) =>
                presented is not null && string.Equals(presented.Thumbprint, expected, StringComparison.OrdinalIgnoreCase),
        };
        _https = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{httpsPort}") };
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}") };
        return (httpsPort, httpPort);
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

    private static async Task<HttpResponseMessage> Post(HttpClient client, string id, string? key)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, "/events/webhook")
        {
            Content = new StringContent(Body(id), Encoding.UTF8, "application/json"),
        };
        if (key is not null)
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }

        return await client.SendAsync(req, Ct);
    }

    // A separate connection, as the acceptance asks: not the host's own context.
    private async Task<List<string>> StoredEventIds()
    {
        await using var db = new EagleEyesDbContext(_db);
        return await db.Events.AsNoTracking().Select(e => e.EventId).ToListAsync(Ct);
    }

    private EventCounters Counters => _app!.Services.GetRequiredService<EventCounters>();

    [Fact]
    public async Task Https_with_the_right_key_is_accepted_and_the_row_is_readable()
    {
        var key = NewKey();
        await StartAsync(key);
        using var r = await Post(_https!, "https-ok", key);

        Assert.True(r.IsSuccessStatusCode, $"status {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync(Ct)}");
        Assert.Equal(["https-ok"], await StoredEventIds());
        Assert.Equal(0, Counters.InsecureRefused);
        Assert.Equal(0, Counters.Unauthenticated);
    }

    [Fact]
    public async Task Https_with_a_wrong_key_is_401_and_nothing_is_stored()
    {
        await StartAsync(NewKey());
        using var r = await Post(_https!, "https-wrong", NewKey());

        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Empty(await StoredEventIds());
        Assert.Equal(0, Counters.InsecureRefused);
        Assert.Equal(1, Counters.Unauthenticated);
    }

    [Fact]
    public async Task Https_with_no_authorization_header_is_401()
    {
        await StartAsync(NewKey());
        using var r = await Post(_https!, "https-none", null);

        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Empty(await StoredEventIds());
        Assert.Equal(1, Counters.Unauthenticated);
    }

    [Fact]
    public async Task The_same_host_on_a_plain_http_listener_is_403_and_counted()
    {
        var key = NewKey();
        await StartAsync(key);
        using var r = await Post(_http!, "http-refused", key);

        Assert.Equal(HttpStatusCode.Forbidden, r.StatusCode);
        Assert.Empty(await StoredEventIds());
        Assert.Equal(1, Counters.InsecureRefused);
    }

    [Fact]
    public async Task A_client_that_trusts_a_different_certificate_cannot_connect()
    {
        await StartAsync(NewKey());
        using var other = NewSelfSignedCert();
        using var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, presented, _, _) =>
                presented is not null && presented.Thumbprint == other.Thumbprint,
        };
        using var client = new HttpClient(handler) { BaseAddress = _https!.BaseAddress };

        await Assert.ThrowsAsync<HttpRequestException>(() => Post(client, "https-untrusted", NewKey()));
        Assert.Empty(await StoredEventIds());
    }
}
