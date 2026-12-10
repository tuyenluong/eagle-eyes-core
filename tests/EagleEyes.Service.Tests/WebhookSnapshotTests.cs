using System.Net;
using System.Net.Http.Headers;
using System.Text;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Events;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests;

/// <summary>Proposal, not decided by the owner: the S9w webhook with an optional multipart snapshot, on a real host and SQLite file.</summary>
public sealed class WebhookSnapshotTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-webhook-snap-");
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private readonly string _key = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));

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
            $"--Clips:StoreRoot={Path.Combine(_temp.FullName, "objects")}",
            "--EventWebhook:Enabled=true",
            "--EventWebhook:AllowInsecureHttp=true",
            $"--EventWebhook:Servers:ai-test:KeyHash={WebhookAuth.HashKey(_key)}",
            // No broker is listening: the republish fails, is logged, and never changes the answer.
            "--EventBus:Host=127.0.0.1",
            $"--EventBus:Port={PlaybackEndpointTests.FreePort()}",
            "--EventBus:UseTls=false",
        ]);
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _key);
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

    private static byte[] Jpeg(int length)
    {
        var b = new byte[length];
        new Random(7).NextBytes(b);
        b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF;
        return b;
    }

    private Task<HttpResponseMessage> PostMultipart(string id, byte[]? snapshot, string type = "image/jpeg")
    {
        var form = new MultipartFormDataContent();
        var json = new StringContent(JsonFormatter.Default.Format(Valid(id)), Encoding.UTF8, "application/json");
        form.Add(json, "event");
        if (snapshot is not null)
        {
            var part = new ByteArrayContent(snapshot);
            part.Headers.ContentType = new MediaTypeHeaderValue(type);
            form.Add(part, "snapshot", "frame.jpg");
        }

        return _http.PostAsync("/events/webhook", form, Ct);
    }

    private async Task<(int Events, List<Snapshot> Snapshots)> Rows(string id)
    {
        await using var db = new EagleEyesDbContext(_db);
        return (await db.Events.CountAsync(e => e.EventId == id, Ct), await db.Snapshots.Where(s => s.EventId == id).ToListAsync(Ct));
    }

    [Fact]
    public async Task Multipart_with_event_and_snapshot_stores_the_row_and_the_exact_bytes()
    {
        var bytes = Jpeg(50_000);
        using var r = await PostMultipart("snap-one", bytes);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var (events, snaps) = await Rows("snap-one");
        Assert.Equal(1, events);
        var snap = Assert.Single(snaps);
        Assert.Equal("site-test/cam01/snap-one/snapshot.jpg", snap.ObjectKey);
        Assert.Equal(bytes.Length, snap.SizeBytes);
        await using var stream = await _app.Services.GetRequiredService<IObjectStore>().OpenReadAsync(snap.ObjectKey, Ct);
        Assert.NotNull(stream);
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, Ct);
        Assert.Equal(bytes, ms.ToArray());
    }

    [Fact]
    public async Task Multipart_with_event_only_is_stored_without_a_snapshot()
    {
        using var r = await PostMultipart("snap-none", null);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var (events, snaps) = await Rows("snap-none");
        Assert.Equal(1, events);
        Assert.Empty(snaps);
    }

    [Fact]
    public async Task The_same_event_posted_twice_with_a_snapshot_keeps_one_row_and_one_snapshot()
    {
        var bytes = Jpeg(1000);
        using var first = await PostMultipart("snap-twice", bytes);
        using var second = await PostMultipart("snap-twice", bytes);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var (events, snaps) = await Rows("snap-twice");
        Assert.Equal(1, events);
        Assert.Single(snaps);
        Assert.Single(Directory.GetFiles(Path.Combine(_temp.FullName, "objects"), "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task An_oversize_snapshot_is_413_and_nothing_is_stored()
    {
        using var r = await PostMultipart("snap-big", Jpeg((2 * 1024 * 1024) + 1));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
        var (events, snaps) = await Rows("snap-big");
        Assert.Equal(0, events);
        Assert.Empty(snaps);
    }

    [Fact]
    public async Task A_snapshot_that_is_not_an_image_is_415_and_nothing_is_stored()
    {
        using var r = await PostMultipart("snap-bad", Encoding.ASCII.GetBytes("not an image"));

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, r.StatusCode);
        Assert.Equal(0, (await Rows("snap-bad")).Events);
    }

    [Fact]
    public async Task Multipart_without_a_key_is_refused_before_the_body_is_read()
    {
        using var anon = new HttpClient { BaseAddress = _http.BaseAddress };
        using var form = new MultipartFormDataContent { { new StringContent("{}", Encoding.UTF8, "application/json"), "event" } };
        using var r = await anon.PostAsync("/events/webhook", form, Ct);

        Assert.InRange((int)r.StatusCode, 401, 403);
    }

    [Fact]
    public async Task The_plain_json_body_still_works()
    {
        using var r = await _http.PostAsync("/events/webhook",
            new StringContent(JsonFormatter.Default.Format(Valid("snap-plain")), Encoding.UTF8, "application/json"), Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var (events, snaps) = await Rows("snap-plain");
        Assert.Equal(1, events);
        Assert.Empty(snaps);
    }
}
