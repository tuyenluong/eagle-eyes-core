using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using EagleEyes.Data;
using EagleEyes.Service.Playback;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EagleEyes.Service.Tests;

/// <summary>The playback-by-time endpoint, on a real host over real HTTP/1.1 with a real SQLite file and real files.</summary>
public sealed class PlaybackEndpointTests : IAsyncLifetime
{
    private const string Cam = "cam01";
    private static readonly DateTimeOffset Start = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset End = Start.AddSeconds(60);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-playback-");
    private readonly CapturingLoggerProvider _logs = new();
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication _app = null!;
    private HttpClient _http = null!;
    private string _root = null!;

    public async ValueTask InitializeAsync()
    {
        _root = Path.Combine(_temp.FullName, "segments");
        Directory.CreateDirectory(Path.Combine(_root, Cam));
        _db = EagleEyesDb.Options(Path.Combine(_temp.FullName, "vms.db"));
        await using (var db = new EagleEyesDbContext(_db))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Data.Camera { CameraId = Cam, SiteId = "site-test", Name = Cam, CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        var port = FreePort();
        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
            "--MediaServer:ReconcileEnabled=false",
            $"--EventBus:DatabasePath={Path.Combine(_temp.FullName, "vms.db")}",
            $"--Recording:OutputRoot={_root}",
        ], s => s.AddLogging(b => b.AddProvider(_logs)));
        await _app.StartAsync(Ct);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _app.DisposeAsync();
        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    internal static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static string Iso(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O", CultureInfo.InvariantCulture));

    private async Task<string> AddSegment(byte[] content, string? path = null, DateTimeOffset? start = null, DateTimeOffset? end = null, bool write = true)
    {
        path ??= Path.Combine(_root, Cam, "seg1.ts");
        if (write) await File.WriteAllBytesAsync(path, content, Ct);
        await using var db = new EagleEyesDbContext(_db);
        db.RecordingSegments.Add(new RecordingSegment
        {
            CameraId = Cam, Path = path, StartedAt = start ?? Start, EndedAt = end ?? End, SizeBytes = content.Length,
        });
        await db.SaveChangesAsync(Ct);
        return path;
    }

    private static byte[] Bytes(int n)
    {
        var b = new byte[n];
        new Random(5).NextBytes(b);
        return b;
    }

    private static async Task AssertNotAvailable(HttpResponseMessage r, HttpStatusCode code, string status, string reason)
    {
        Assert.Equal(code, r.StatusCode);
        using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal(status, doc.RootElement.GetProperty("status").GetString());
        Assert.Equal(reason, doc.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task A_covered_instant_returns_the_whole_file_with_range_support_and_segment_times()
    {
        var content = Bytes(5000);
        await AddSegment(content);

        using var r = await _http.GetAsync($"/playback/{Cam}?at={Iso(Start.AddSeconds(30))}", Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("video/mp2t", r.Content.Headers.ContentType?.MediaType);
        Assert.Equal("bytes", Assert.Single(r.Headers.AcceptRanges));
        Assert.Equal(Start, DateTimeOffset.Parse(r.Headers.GetValues("X-Segment-Start").Single(), CultureInfo.InvariantCulture));
        Assert.Equal(End, DateTimeOffset.Parse(r.Headers.GetValues("X-Segment-End").Single(), CultureInfo.InvariantCulture));
        Assert.Equal(content, await r.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task A_range_request_returns_206_with_exactly_those_bytes()
    {
        var content = Bytes(5000);
        await AddSegment(content);
        using var req = new HttpRequestMessage(HttpMethod.Get, $"/playback/{Cam}?at={Iso(Start)}");
        req.Headers.Range = new RangeHeaderValue(100, 1099);

        using var r = await _http.SendAsync(req, Ct);

        Assert.Equal(HttpStatusCode.PartialContent, r.StatusCode);
        Assert.Equal("bytes 100-1099/5000", r.Content.Headers.ContentRange?.ToString());
        Assert.Equal(content.AsSpan(100, 1000).ToArray(), await r.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task The_start_is_inclusive_and_the_end_is_exclusive()
    {
        await AddSegment(Bytes(2000));
        using var atStart = await _http.GetAsync($"/playback/{Cam}?at={Iso(Start)}", Ct);
        using var atEnd = await _http.GetAsync($"/playback/{Cam}?at={Iso(End)}", Ct);

        Assert.Equal(HttpStatusCode.OK, atStart.StatusCode);
        await AssertNotAvailable(atEnd, HttpStatusCode.NotFound, "not-available", "no-footage");
    }

    [Fact]
    public async Task An_offset_time_is_converted_to_utc()
    {
        await AddSegment(Bytes(2000));
        var local = Uri.EscapeDataString("2026-12-08T17:00:30+07:00");

        using var r = await _http.GetAsync($"/playback/{Cam}?at={local}", Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task An_unknown_camera_is_404_unknown_camera()
    {
        await AddSegment(Bytes(2000));
        using var r = await _http.GetAsync($"/playback/nope?at={Iso(Start)}", Ct);
        await AssertNotAvailable(r, HttpStatusCode.NotFound, "not-available", "unknown-camera");
    }

    [Fact]
    public async Task No_row_covering_the_instant_is_404_no_footage()
    {
        await AddSegment(Bytes(2000));
        using var r = await _http.GetAsync($"/playback/{Cam}?at={Iso(Start.AddHours(-1))}", Ct);
        await AssertNotAvailable(r, HttpStatusCode.NotFound, "not-available", "no-footage");
    }

    [Fact]
    public async Task A_segment_still_being_written_is_not_served()
    {
        var path = Path.Combine(_root, Cam, "open.ts");
        await File.WriteAllBytesAsync(path, Bytes(2000), Ct);
        await using (var db = new EagleEyesDbContext(_db))
        {
            db.RecordingSegments.Add(new RecordingSegment { CameraId = Cam, Path = path, StartedAt = Start, EndedAt = null });
            await db.SaveChangesAsync(Ct);
        }

        using var r = await _http.GetAsync($"/playback/{Cam}?at={Iso(Start.AddSeconds(5))}", Ct);
        await AssertNotAvailable(r, HttpStatusCode.NotFound, "not-available", "no-footage");
    }

    [Fact]
    public async Task A_row_whose_file_is_gone_is_404_file_missing_and_warns_with_camera_and_file_name()
    {
        await AddSegment(Bytes(10), write: false);

        using var r = await _http.GetAsync($"/playback/{Cam}?at={Iso(Start.AddSeconds(1))}", Ct);

        await AssertNotAvailable(r, HttpStatusCode.NotFound, "not-available", "file-missing");
        var warning = Assert.Single(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("seg1.ts"));
        Assert.Contains(Cam, warning.Message);
    }

    [Fact]
    public async Task A_row_outside_the_segment_root_is_never_served()
    {
        var outside = Path.Combine(_temp.FullName, "secret.ts");
        await AddSegment(Bytes(2000), outside);
        var traversal = Path.Combine(_root, Cam, "..", "..", "secret.ts");
        await AddSegment(Bytes(2000), traversal, Start.AddHours(1), End.AddHours(1));

        using var a = await _http.GetAsync($"/playback/{Cam}?at={Iso(Start.AddSeconds(1))}", Ct);
        using var b = await _http.GetAsync($"/playback/{Cam}?at={Iso(Start.AddHours(1).AddSeconds(1))}", Ct);

        await AssertNotAvailable(a, HttpStatusCode.NotFound, "not-available", "no-footage");
        await AssertNotAvailable(b, HttpStatusCode.NotFound, "not-available", "no-footage");
    }

    [Theory]
    [InlineData("", "missing-at")]
    [InlineData("?at=", "missing-at")]
    [InlineData("?at=yesterday-ish", "invalid-at")]
    public async Task A_missing_or_unparseable_at_is_400_with_a_reason(string query, string reason)
    {
        using var r = await _http.GetAsync($"/playback/{Cam}{query}", Ct);
        await AssertNotAvailable(r, HttpStatusCode.BadRequest, "bad-request", reason);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Capture(this);

        public void Dispose() { }

        private sealed class Capture(CapturingLoggerProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                lock (owner.Entries) owner.Entries.Add((logLevel, formatter(state, exception)));
            }
        }
    }
}

/// <summary>The real proof: a real host, a real ffmpeg-made H.264 segment, and ffprobe reading and seeking it over HTTP/1.1.</summary>
public sealed class PlaybackLiveTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Ffprobe_reads_and_seeks_a_real_segment_over_http()
    {
        if (OperatingSystem.IsWindows()) return;
        var ffmpeg = FindOnPath("ffmpeg");
        var ffprobe = FindOnPath("ffprobe");
        if (ffmpeg is null || ffprobe is null) return;

        var temp = Directory.CreateTempSubdirectory("eagleeyes-playback-live-");
        try
        {
            var root = Path.Combine(temp.FullName, "segments");
            Directory.CreateDirectory(Path.Combine(root, "cam01"));
            var file = Path.Combine(root, "cam01", "seg.ts");
            var (code, _, err) = await RunAsync(ffmpeg,
                ["-v", "error", "-f", "lavfi", "-i", "testsrc=size=320x240:rate=15", "-t", "10", "-c:v", "libx264", "-preset", "ultrafast",
                 "-pix_fmt", "yuv420p", "-force_key_frames", "expr:gte(t,n_forced*2)", "-f", "mpegts", file]);
            if (code != 0) return; // no libx264 in this ffmpeg
            Assert.True(File.Exists(file), err);

            var dbPath = Path.Combine(temp.FullName, "vms.db");
            var dbOptions = EagleEyesDb.Options(dbPath);
            var start = DateTimeOffset.UtcNow.AddMinutes(-5);
            await using (var db = new EagleEyesDbContext(dbOptions))
            {
                await db.Database.MigrateAsync(Ct);
                db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
                db.Cameras.Add(new Data.Camera { CameraId = "cam01", SiteId = "site-test", Name = "cam01", CreatedAt = DateTimeOffset.UtcNow });
                db.RecordingSegments.Add(new RecordingSegment
                {
                    CameraId = "cam01", Path = file, StartedAt = start, EndedAt = start.AddSeconds(10), SizeBytes = new FileInfo(file).Length,
                });
                await db.SaveChangesAsync(Ct);
            }

            var port = PlaybackEndpointTests.FreePort();
            await using var app = EagleEyesHost.Build(
            [
                "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
                $"--Kestrel:Endpoints:Health:Url=http://127.0.0.1:{port}",
                "--MediaServer:ReconcileEnabled=false",
                $"--EventBus:DatabasePath={dbPath}",
                $"--Recording:OutputRoot={root}",
            ]);
            await app.StartAsync(Ct);

            var at = Uri.EscapeDataString(start.AddSeconds(3).ToString("O", CultureInfo.InvariantCulture));
            var url = $"http://127.0.0.1:{port}/playback/cam01?at={at}";

            var (pc, pout, perr) = await RunAsync(ffprobe,
                ["-v", "error", "-show_entries", "format=duration:stream=codec_name", "-of", "default=nw=1", url]);
            output.WriteLine("ffprobe: " + pout.Replace('\n', ' '));
            Assert.True(pc == 0, perr);
            Assert.Contains("codec_name=h264", pout);
            var duration = double.Parse(pout.Split('\n').First(l => l.StartsWith("duration=", StringComparison.Ordinal))[9..].Trim(), CultureInfo.InvariantCulture);
            Assert.InRange(duration, 9.0, 11.0);

            // Seek to 6 s over HTTP and to the same point in the local file: testsrc paints a running clock,
            // so the same picture proves the seek landed on the same frame, and a different one from 0 s proves it moved.
            async Task<byte[]> FrameAsync(string input, string seek, string name)
            {
                var png = Path.Combine(temp.FullName, name);
                var (c, _, e) = await RunAsync(ffmpeg, ["-v", "error", "-ss", seek, "-i", input, "-frames:v", "1", "-y", png]);
                Assert.True(c == 0 && File.Exists(png), e);
                return await File.ReadAllBytesAsync(png, Ct);
            }

            var overHttp = await FrameAsync(url, "6", "http6.png");
            var local = await FrameAsync(file, "6", "local6.png");
            var first = await FrameAsync(url, "0", "http0.png");
            output.WriteLine($"seek 6s over HTTP: frame png {overHttp.Length} bytes, identical to local-file seek: {overHttp.SequenceEqual(local)}; differs from 0s frame: {!overHttp.SequenceEqual(first)}");
            Assert.Equal(local, overHttp);
            Assert.NotEqual(first, overHttp);
        }
        finally
        {
            try { temp.Delete(recursive: true); } catch (IOException) { }
        }
    }

    private static async Task<(int Code, string Out, string Err)> RunAsync(string exe, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        p.StandardInput.Close();
        var o = p.StandardOutput.ReadToEndAsync(Ct);
        var e = p.StandardError.ReadToEndAsync(Ct);
        await p.WaitForExitAsync(Ct);
        return (p.ExitCode, await o, await e);
    }

    private static string? FindOnPath(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
            .Select(d => Path.Combine(d, name)).FirstOrDefault(File.Exists);
}
