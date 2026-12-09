using System.Collections.Concurrent;
using System.Net;
using System.Text.Json.Nodes;
using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Cameras;
using EagleEyes.Service.MediaServer;
using EagleEyes.Service.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Tests;

/// <summary>
/// The recorder and the MediaMTX path control follow a camera add or remove on the database source without a
/// restart. Real SQLite through <see cref="DatabaseCameraSource"/>; the recorder and MediaMTX are fakes.
/// </summary>
public sealed class CameraFollowTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string _dir = null!;
    private DatabaseCameraSource _source = null!;
    private readonly FakeRecorder _recorder = new();

    public async ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-follow-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        var options = EagleEyesDb.Options(Path.Combine(_dir, "vms.db"));
        await using (var db = new EagleEyesDbContext(options))
        {
            await db.Database.MigrateAsync(Ct);
        }
        _source = new DatabaseCameraSource(options);
    }

    public ValueTask DisposeAsync()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
        return ValueTask.CompletedTask;
    }

    private static CameraInfo Cam(string id, bool enabled = true) =>
        new(id, id, id, enabled, new Uri($"rtsp://192.0.2.10:554/{id}"));

    private RecordingHostedService Recording() =>
        new(true, () => _recorder, _source, NullLogger<RecordingHostedService>.Instance, _source);

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) Assert.Fail("Condition not met in time.");
            await Task.Delay(20, Ct);
        }
    }

    private static int Count(IEnumerable<CameraId> calls, string id) => calls.Count(c => c.Value == id);

    [Fact]
    public async Task Added_camera_starts_exactly_one_recorder_and_leaves_running_ones_alone()
    {
        Assert.Equal(CameraWriteResult.Ok, await _source.AddAsync(Cam("cam01"), Ct));
        using var service = Recording();
        await service.StartAsync(Ct);
        await service.Starting;
        Assert.Equal(["cam01"], _recorder.StartCalls.Select(c => c.Value));

        Assert.Equal(CameraWriteResult.Ok, await _source.AddAsync(Cam("cam02"), Ct));
        await WaitUntil(() => Count(_recorder.StartCalls, "cam02") == 1);
        await WaitUntil(() => service.Resyncs >= 1);

        Assert.Equal(1, Count(_recorder.StartCalls, "cam01"));
        Assert.Equal(1, Count(_recorder.StartCalls, "cam02"));
        Assert.Empty(_recorder.StopCalls);

        await service.StopAsync(Ct);
        Assert.Empty(_recorder.Running);
    }

    [Fact]
    public async Task Removed_camera_is_stopped_and_the_others_keep_recording()
    {
        await _source.AddAsync(Cam("cam01"), Ct);
        await _source.AddAsync(Cam("cam02"), Ct);
        using var service = Recording();
        await service.StartAsync(Ct);
        await service.Starting;

        Assert.Equal(CameraWriteResult.Ok, await _source.RemoveAsync("cam02", Ct));
        await WaitUntil(() => Count(_recorder.StopCalls, "cam02") == 1);

        Assert.Equal(["cam01"], _recorder.Running.Select(c => c.Value));
        Assert.Equal(0, Count(_recorder.StopCalls, "cam01"));
        Assert.Equal(1, Count(_recorder.StartCalls, "cam01"));

        await service.StopAsync(Ct);
        // The removed camera is not stopped a second time at host stop.
        Assert.Equal(1, Count(_recorder.StopCalls, "cam02"));
        Assert.Equal(1, Count(_recorder.StopCalls, "cam01"));
    }

    [Fact]
    public async Task Quick_changes_converge_and_a_failing_camera_does_not_block_the_others()
    {
        using var service = Recording();
        await service.StartAsync(Ct);
        await service.Starting;
        _recorder.FailStart.Add(new CameraId("bad"));

        await Task.WhenAll(
            _source.AddAsync(Cam("bad"), Ct),
            _source.AddAsync(Cam("cam01"), Ct),
            _source.AddAsync(Cam("cam02"), Ct));
        await _source.AddAsync(Cam("cam03", enabled: false), Ct);
        await _source.RemoveAsync("cam02", Ct);
        await WaitUntil(() => _recorder.Running.Select(c => c.Value).Order().SequenceEqual(["cam01"]));

        Assert.Equal(1, Count(_recorder.StartCalls, "cam01"));
        Assert.True(Count(_recorder.StartCalls, "cam02") <= 1);
        Assert.Equal(0, Count(_recorder.StartCalls, "cam03"));
        Assert.True(Count(_recorder.StartCalls, "bad") >= 1);
        await service.StopAsync(Ct);
    }

    [Fact]
    public async Task Without_a_change_signal_nothing_follows_the_list()
    {
        // The configuration source has no signal; the service behaves as before: start-time list only.
        await _source.AddAsync(Cam("cam01"), Ct);
        using var service = new RecordingHostedService(true, () => _recorder, _source, NullLogger<RecordingHostedService>.Instance);
        await service.StartAsync(Ct);
        await service.Starting;

        await _source.AddAsync(Cam("cam02"), Ct);
        await Task.Delay(200, Ct);

        Assert.Equal(["cam01"], _recorder.StartCalls.Select(c => c.Value));
        Assert.Equal(0, service.Resyncs);
        await service.StopAsync(Ct);
    }

    [Fact]
    public async Task Path_control_adds_and_removes_the_path_on_a_change_without_waiting_for_a_tick()
    {
        await _source.AddAsync(Cam("cam01"), Ct);
        var mtx = new FakeMediaMtx();
        var client = new MediaMtxClient(new HttpClient(mtx) { BaseAddress = new Uri("http://mediamtx.test/") });
        var reconciler = new PathReconciler(client, _source, new ConfigurationBuilder().Build(), NullLogger<PathReconciler>.Instance);
        // An interval far beyond the test, so only the change signal can explain a pass.
        var options = Options.Create(new MediaServerOptions { ReconcileInterval = TimeSpan.FromHours(1) });
        using var service = new MediaServerReconcileService(reconciler, options, NullLogger<MediaServerReconcileService>.Instance, _source);

        await service.StartAsync(Ct);
        await WaitUntil(() => service.Passes >= 1);
        Assert.Equal(["cam01"], mtx.Names);

        await _source.AddAsync(Cam("cam02"), Ct);
        await WaitUntil(() => mtx.Names.SequenceEqual(["cam01", "cam02"]));
        Assert.Equal(1, mtx.Adds.Count(n => n == "cam02"));
        Assert.Equal(1, mtx.Adds.Count(n => n == "cam01"));

        await _source.RemoveAsync("cam02", Ct);
        await WaitUntil(() => mtx.Names.SequenceEqual(["cam01"]));
        Assert.Equal(["cam02"], mtx.Deletes);
        Assert.Equal(1, mtx.Adds.Count(n => n == "cam01"));

        await service.StopAsync(Ct);
    }

    [Fact]
    public async Task Host_registers_the_change_signal_only_for_the_database_source()
    {
        string[] common =
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            "--MediaServer:ReconcileEnabled=false", "--EventBus:Enabled=false",
            $"--EventBus:DatabasePath={Path.Combine(_dir, "vms.db")}",
        ];

        await using var configured = EagleEyesHost.Build(common);
        Assert.Null(configured.Services.GetService<ICameraChangeNotifier>());
        Assert.IsType<ConfigurationCameraSource>(configured.Services.GetRequiredService<ICameraSource>());

        await using var database = EagleEyesHost.Build([.. common, "--Cameras:Source=Database"]);
        Assert.Same(database.Services.GetRequiredService<ICameraStore>(), database.Services.GetRequiredService<ICameraChangeNotifier>());
    }

    private sealed class FakeRecorder : IRecorder
    {
        private readonly ConcurrentDictionary<CameraId, bool> _running = new();

        public ConcurrentBag<CameraId> FailStart { get; } = [];
        public ConcurrentQueue<CameraId> StartCalls { get; } = new();
        public ConcurrentQueue<CameraId> StopCalls { get; } = new();
        public IEnumerable<CameraId> Running => _running.Keys;
        public SeamVersion Version => new(IRecorder.CurrentVersion);

        public Task StartAsync(CameraId camera, CancellationToken cancellationToken)
        {
            StartCalls.Enqueue(camera);
            if (FailStart.Contains(camera)) throw new InvalidOperationException("start refused");
            if (!_running.TryAdd(camera, true)) throw new InvalidOperationException($"{camera} started twice");
            return Task.CompletedTask;
        }

        public Task StopAsync(CameraId camera, CancellationToken cancellationToken)
        {
            StopCalls.Enqueue(camera);
            _running.TryRemove(camera, out _);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RecorderStatus>> GetStatusAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RecorderStatus>>(
                [.. _running.Keys.Select(c => new RecorderStatus(c, true, DateTimeOffset.UnixEpoch))]);
    }

    /// <summary>The slice of the MediaMTX v3 config API that <see cref="MediaMtxClient"/> uses, in memory.</summary>
    private sealed class FakeMediaMtx : HttpMessageHandler
    {
        private readonly ConcurrentDictionary<string, JsonObject> _paths = new();

        public ConcurrentQueue<string> Adds { get; } = new();
        public ConcurrentQueue<string> Deletes { get; } = new();
        public IEnumerable<string> Names => _paths.Keys.Order(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            var name = Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]);
            if (path.StartsWith("/v3/config/paths/list", StringComparison.Ordinal))
            {
                var items = new JsonArray([.. _paths.Values.Select(p => (JsonNode)p.DeepClone())]);
                return Json(new JsonObject { ["pageCount"] = 1, ["items"] = items });
            }
            if (path.StartsWith("/v3/config/paths/get/", StringComparison.Ordinal))
            {
                return _paths.TryGetValue(name, out var p) ? Json((JsonObject)p.DeepClone()) : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (path.StartsWith("/v3/config/paths/add/", StringComparison.Ordinal) || path.StartsWith("/v3/config/paths/replace/", StringComparison.Ordinal))
            {
                var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(cancellationToken))!.AsObject();
                body["name"] = name;
                _paths[name] = body;
                if (path.Contains("/add/", StringComparison.Ordinal)) Adds.Enqueue(name);
                return new HttpResponseMessage(HttpStatusCode.OK);
            }
            if (path.StartsWith("/v3/config/paths/delete/", StringComparison.Ordinal))
            {
                Deletes.Enqueue(name);
                return _paths.TryRemove(name, out _) ? new HttpResponseMessage(HttpStatusCode.OK) : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(JsonNode node) =>
            new(HttpStatusCode.OK) { Content = new StringContent(node.ToJsonString(), System.Text.Encoding.UTF8, "application/json") };
    }
}
