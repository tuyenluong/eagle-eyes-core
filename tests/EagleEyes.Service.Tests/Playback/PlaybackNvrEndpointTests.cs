using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using EagleEyes.Core;
using EagleEyes.Core.Nvr;
using EagleEyes.Data;
using EagleEyes.Service.Playback.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests.Playback;

/// <summary>An in-test NVR: one recording per channel, a fetch writes known bytes.</summary>
internal sealed class EndpointFakeNvr(string scratch, byte[] content) : INvrAdapter
{
    public List<NvrRecording> Recordings { get; } = [];
    public int Fetches { get; private set; }
    public SeamVersion Version => new(INvrAdapter.CurrentVersion);
    public Task<IReadOnlyList<NvrChannel>> ListChannelsAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<Uri> GetLiveUriAsync(NvrChannelId channel, CancellationToken ct) => throw new NotSupportedException();
    public Task<NvrHealth> GetHealthAsync(CancellationToken ct) => throw new NotSupportedException();

    public Task<IReadOnlyList<NvrRecording>> FindRecordingsAsync(NvrChannelId channel, NvrTimeRange range, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NvrRecording>>(Recordings.Where(r => r.Channel == channel && r.Range.Overlaps(range)).ToList());

    public Task<NvrFetchedWindow> FetchWindowAsync(NvrChannelId channel, NvrTimeRange range, CancellationToken ct)
    {
        Fetches++;
        var path = Path.Combine(scratch, $"fetch-{Fetches}.mp4");
        File.WriteAllBytes(path, content);
        return Task.FromResult(new NvrFetchedWindow(channel, range, path));
    }
}

/// <summary>The playback endpoint with NVR and Hybrid cameras, on a real in-process host over real HTTP.</summary>
public sealed class PlaybackNvrEndpointTests : IAsyncLifetime
{
    private static readonly DateTimeOffset T = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-playback-nvr-");
    private readonly byte[] _nvrBytes = Enumerable.Range(0, 3000).Select(i => (byte)(i % 251)).ToArray();
    private readonly byte[] _vmsBytes = Enumerable.Range(0, 2000).Select(i => (byte)(i % 13)).ToArray();
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication? _app;
    private HttpClient _http = null!;
    private string _root = null!;
    private EndpointFakeNvr _nvr = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _http?.Dispose();
        if (_app is not null) await _app.DisposeAsync();
        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    private async Task StartAsync(bool registerAdapter)
    {
        _root = Path.Combine(_temp.FullName, "segments");
        Directory.CreateDirectory(Path.Combine(_root, "vms-cam"));
        var scratch = Directory.CreateDirectory(Path.Combine(_temp.FullName, "scratch")).FullName;
        _nvr = new EndpointFakeNvr(scratch, _nvrBytes);
        _db = EagleEyesDb.Options(Path.Combine(_temp.FullName, "vms.db"));
        await using (var db = new EagleEyesDbContext(_db))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "s", Name = "S", CreatedAt = DateTimeOffset.UtcNow });
            foreach (var (id, mode) in new[] { ("vms-cam", RecordingMode.VMS), ("nvr-cam", RecordingMode.NVR), ("hyb-cam", RecordingMode.Hybrid) })
            {
                db.Cameras.Add(new Camera { CameraId = id, SiteId = "s", Name = id, CreatedAt = DateTimeOffset.UtcNow, RecordingModeOverride = mode });
            }

            var vmsFile = Path.Combine(_root, "vms-cam", "seg.ts");
            await File.WriteAllBytesAsync(vmsFile, _vmsBytes, Ct);
            db.RecordingSegments.Add(new RecordingSegment { CameraId = "vms-cam", Path = vmsFile, StartedAt = T, EndedAt = T.AddSeconds(60), SizeBytes = _vmsBytes.Length });
            var hybFile = Path.Combine(_root, "vms-cam", "hyb.ts");
            await File.WriteAllBytesAsync(hybFile, _vmsBytes, Ct);
            db.RecordingSegments.Add(new RecordingSegment { CameraId = "hyb-cam", Path = hybFile, StartedAt = T, EndedAt = T.AddSeconds(60), SizeBytes = _vmsBytes.Length });
            await db.SaveChangesAsync(Ct);
        }

        _nvr.Recordings.Add(new NvrRecording(new NvrChannelId("nvr-cam"), new NvrTimeRange(T, T.AddMinutes(10))));
        _nvr.Recordings.Add(new NvrRecording(new NvrChannelId("hyb-cam"), new NvrTimeRange(T, T.AddMinutes(10))));
        var port = PlaybackEndpointTests.FreePort();
        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={Path.Combine(_temp.FullName, "vms.db")}",
            $"--Recording:OutputRoot={_root}",
        ], s =>
        {
            if (registerAdapter)
            {
                s.AddSingleton<INvrAdapter>(_nvr);
                s.AddSingleton(new NvrWindowCacheOptions(Path.Combine(_temp.FullName, "cache"), 1_000_000, TimeSpan.FromMinutes(5)));
            }
        });
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    private static string Url(string cam, DateTimeOffset at) =>
        $"/playback/{cam}?at={Uri.EscapeDataString(at.ToString("O", CultureInfo.InvariantCulture))}";

    private static HttpRequestMessage Req(string url, long from, long to)
    {
        var r = new HttpRequestMessage(HttpMethod.Get, url);
        r.Headers.Range = new RangeHeaderValue(from, to);
        return r;
    }

    [Fact]
    public async Task The_same_request_shape_works_for_a_vms_camera_and_an_nvr_camera()
    {
        await StartAsync(registerAdapter: true);
        var at = T.AddSeconds(10);

        foreach (var (cam, content) in new[] { ("vms-cam", _vmsBytes), ("nvr-cam", _nvrBytes) })
        {
            using var whole = await _http.GetAsync(Url(cam, at), Ct);
            Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
            Assert.Equal("bytes", Assert.Single(whole.Headers.AcceptRanges));
            Assert.NotEmpty(whole.Headers.GetValues("X-Segment-Start"));
            Assert.NotEmpty(whole.Headers.GetValues("X-Segment-End"));
            Assert.Equal(content, await whole.Content.ReadAsByteArrayAsync(Ct));

            using var part = await _http.SendAsync(Req(Url(cam, at), 100, 599), Ct);
            Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
            Assert.Equal($"bytes 100-599/{content.Length}", part.Content.Headers.ContentRange?.ToString());
            Assert.Equal(content.AsSpan(100, 500).ToArray(), await part.Content.ReadAsByteArrayAsync(Ct));
        }
    }

    [Fact]
    public async Task An_nvr_window_is_fetched_once_and_then_served_from_the_cache()
    {
        await StartAsync(registerAdapter: true);

        using var a = await _http.GetAsync(Url("nvr-cam", T.AddSeconds(5)), Ct);
        using var b = await _http.GetAsync(Url("nvr-cam", T.AddSeconds(5)), Ct);

        Assert.Equal(HttpStatusCode.OK, a.StatusCode);
        Assert.Equal(HttpStatusCode.OK, b.StatusCode);
        Assert.Equal(1, _nvr.Fetches);
        Assert.Equal("video/mp4", a.Content.Headers.ContentType?.MediaType);
        Assert.Equal(T.AddSeconds(5), DateTimeOffset.Parse(a.Headers.GetValues("X-Segment-Start").Single(), CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task A_hybrid_camera_serves_our_segment_where_it_has_one_and_the_nvr_where_it_does_not()
    {
        await StartAsync(registerAdapter: true);

        using var ours = await _http.GetAsync(Url("hyb-cam", T.AddSeconds(10)), Ct);
        using var nvr = await _http.GetAsync(Url("hyb-cam", T.AddMinutes(5)), Ct);

        Assert.Equal(_vmsBytes, await ours.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(_nvrBytes, await nvr.Content.ReadAsByteArrayAsync(Ct));
        Assert.Equal(1, _nvr.Fetches);
    }

    [Fact]
    public async Task An_instant_the_nvr_did_not_record_is_not_available()
    {
        await StartAsync(registerAdapter: true);

        using var r = await _http.GetAsync(Url("nvr-cam", T.AddHours(3)), Ct);

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal("no-footage", doc.RootElement.GetProperty("reason").GetString());
        Assert.Equal(0, _nvr.Fetches);
    }

    [Theory]
    [InlineData("nvr-cam")]
    [InlineData("hyb-cam")]
    public async Task Without_an_nvr_adapter_registered_an_nvr_request_fails_cleanly_with_503(string cam)
    {
        await StartAsync(registerAdapter: false);

        using var r = await _http.GetAsync(Url(cam, T.AddMinutes(5)), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal("nvr-not-configured", doc.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Without_an_nvr_adapter_a_vms_camera_still_plays()
    {
        await StartAsync(registerAdapter: false);

        using var r = await _http.GetAsync(Url("vms-cam", T.AddSeconds(10)), Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal(_vmsBytes, await r.Content.ReadAsByteArrayAsync(Ct));
    }
}
