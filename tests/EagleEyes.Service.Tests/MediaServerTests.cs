using System.Net;
using System.Text.Json.Nodes;
using EagleEyes.Core;
using EagleEyes.Service.Cameras;
using EagleEyes.Service.MediaServer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace EagleEyes.Service.Tests;

/// <summary>Drives the REST client and the reconciler against a REAL MediaMTX process on loopback.</summary>
public sealed class MediaServerTests
{
    // Obviously fake test-only values. They exist only in test code, never in a shipped file.
    private const string FakeUser = "testuser-fake";
    private const string FakePass = "not-a-real-password";

    private static string DeployConfig => Path.Combine(Prereq.RepoRoot(), "deploy", "mediamtx", "mediamtx.yml");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static MediaMtxClient ClientFor(MediaMtxProcess mtx) => new(new HttpClient { BaseAddress = mtx.ApiBase, Timeout = TimeSpan.FromSeconds(5) });

    private sealed class ListSource(params CameraInfo[] cameras) : ICameraSource
    {
        public Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<CameraInfo>>(cameras);
    }

    private static PathReconciler ReconcilerFor(MediaMtxClient client, IConfiguration config, params CameraInfo[] cameras) =>
        new(client, new ListSource(cameras), config, NullLogger<PathReconciler>.Instance);

    private static IConfiguration NoCredentials => new ConfigurationBuilder().Build();

    private static async Task Eventually(Func<Task<bool>> condition, int seconds, string what)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            if (await condition()) return;
            await Task.Delay(250, Ct);
        }
        Assert.Fail($"Timed out after {seconds}s waiting for: {what}");
    }

    [Fact]
    public async Task Client_adds_lists_updates_and_removes_a_path_on_a_real_MediaMTX()
    {
        await using var mtx = await MediaMtxProcess.StartAsync(DeployConfig);
        var client = ClientFor(mtx);
        Assert.Equal(1, client.Version.Value);

        await client.AddOrUpdatePathAsync(new CameraId("CamA"), new Uri($"rtsp://{FakeUser}:{FakePass}@127.0.0.1:1/nothing"), false, Ct);
        var listed = await client.ListPathsAsync(Ct);

        var path = Assert.Single(listed);
        Assert.Equal("cama", path.Name); // CameraId normalises to lower case
        Assert.False(path.Ready); // nothing listens on port 1
        Assert.Equal("rtsp://127.0.0.1:1/nothing", path.SourceUrl!.OriginalString); // credentials redacted
        var configured = Assert.Single(await client.ListConfiguredPathsAsync(Ct));
        Assert.DoesNotContain(FakePass, configured.Source); // MediaMTX redacts credentials in its own API answers
        Assert.Equal("rtsp://<redacted>:<redacted>@127.0.0.1:1/nothing", configured.Source);
        Assert.False(configured.SourceOnDemand);

        await client.AddOrUpdatePathAsync(new CameraId("CamA"), new Uri("rtsp://127.0.0.1:1/other"), true, Ct);
        configured = Assert.Single(await client.ListConfiguredPathsAsync(Ct));
        Assert.Equal("rtsp://127.0.0.1:1/other", configured.Source);
        Assert.True(configured.SourceOnDemand);

        await client.RemovePathAsync(new CameraId("CamA"), Ct);
        Assert.Empty(await client.ListPathsAsync(Ct));
        await client.RemovePathAsync(new CameraId("CamA"), Ct); // removing twice is not an error
        Assert.DoesNotContain(FakePass, mtx.Log);
    }

    [Fact]
    public async Task Health_reports_reachable_with_path_state_and_unreachable_when_nothing_listens()
    {
        await using var mtx = await MediaMtxProcess.StartAsync(DeployConfig);
        var client = ClientFor(mtx);
        await client.AddOrUpdatePathAsync(new CameraId("down"), new Uri("rtsp://127.0.0.1:1/x"), false, Ct);

        var health = await client.GetHealthAsync(Ct);
        Assert.True(health.Reachable);
        Assert.False(Assert.Single(health.Paths).Ready);

        var dead = new MediaMtxClient(new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Prereq.FreePort()}/"), Timeout = TimeSpan.FromSeconds(2) });
        var deadHealth = await dead.GetHealthAsync(Ct);
        Assert.False(deadHealth.Reachable);
        Assert.NotNull(deadHealth.Error);
    }

    [Fact]
    public async Task Reconcile_handles_missing_correct_wrong_and_orphan_paths()
    {
        await using var mtx = await MediaMtxProcess.StartAsync(DeployConfig);
        var client = ClientFor(mtx);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"CameraCredentials:right:Username"] = FakeUser,
            [$"CameraCredentials:right:Password"] = FakePass,
        }).Build();

        var rightUrl = new Uri("rtsp://127.0.0.1:1/right");
        // MediaMTX is made to disagree with the configuration:
        await client.AddOrUpdatePathAsync(new CameraId("right"), new Uri($"rtsp://{FakeUser}:{FakePass}@127.0.0.1:1/right"), false, Ct); // correct
        await client.AddOrUpdatePathAsync(new CameraId("wrong"), new Uri("rtsp://127.0.0.1:1/stale"), true, Ct);                          // wrong source and onDemand
        await client.AddOrUpdatePathAsync(new CameraId("orphan"), new Uri("rtsp://127.0.0.1:1/gone"), false, Ct);                          // not in config
        await client.AddOrUpdatePathAsync(new CameraId("off"), new Uri("rtsp://127.0.0.1:1/off"), false, Ct);                              // camera now disabled

        var reconciler = ReconcilerFor(client, config,
            new CameraInfo("right", "Right", "right", true, rightUrl),
            new CameraInfo("wrong", "Wrong", "wrong", true, new Uri("rtsp://127.0.0.1:1/fixed")),
            new CameraInfo("missing", "Missing", "missing", true, new Uri("rtsp://127.0.0.1:1/new")),
            new CameraInfo("off", "Off", "off", false, new Uri("rtsp://127.0.0.1:1/off")),
            new CameraInfo("nosrc", "NoSource", "nosrc", true));

        var report = await reconciler.ReconcileAsync(Ct);

        Assert.Equal(["missing"], report.Added);
        Assert.Equal(["wrong"], report.Updated);
        Assert.Equal(["right"], report.Unchanged);
        Assert.Equal(["off", "orphan"], report.RemovedOrphans.Order());
        Assert.Single(report.Problems); // nosrc has no SourceUrl
        var after = (await client.ListConfiguredPathsAsync(Ct)).ToDictionary(p => p.Name);
        Assert.Equal(["missing", "right", "wrong"], after.Keys.Order());
        Assert.Equal("rtsp://127.0.0.1:1/fixed", after["wrong"].Source);
        Assert.False(after["wrong"].SourceOnDemand);

        // A second pass changes nothing.
        var again = await reconciler.ReconcileAsync(Ct);
        Assert.Empty(again.Added); Assert.Empty(again.Updated); Assert.Empty(again.RemovedOrphans);
    }

    [Fact]
    public async Task Reconcile_restores_paths_after_MediaMTX_restarts_empty()
    {
        var api = Prereq.FreePort(); var rtsp = Prereq.FreePort();
        var camera = new CameraInfo("c1", "C1", "c1", true, new Uri("rtsp://127.0.0.1:1/c1"));
        await using (var first = await MediaMtxProcess.StartAsync(DeployConfig, api, rtsp))
        {
            var reconciler = ReconcilerFor(ClientFor(first), NoCredentials, camera);
            Assert.Equal(["c1"], (await reconciler.ReconcileAsync(Ct)).Added);
        }
        await using var second = await MediaMtxProcess.StartAsync(DeployConfig, api, rtsp);
        var client = ClientFor(second);
        Assert.Empty(await client.ListPathsAsync(Ct)); // a restart loses API-added paths
        Assert.Equal(["c1"], (await ReconcilerFor(client, NoCredentials, camera).ReconcileAsync(Ct)).Added);
    }

    [Fact]
    public async Task Host_reconciles_at_startup_and_removes_the_orphan_after_a_backend_restart()
    {
        await using var mtx = await MediaMtxProcess.StartAsync(DeployConfig);
        var client = ClientFor(mtx);
        string[] Args(params string[] cameras) =>
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            $"--MediaServer:ApiBaseUrl={mtx.ApiBase}", "--MediaServer:ReconcileInterval=00:00:01",
            .. cameras,
        ];
        string[] Cam(int i, string id, bool enabled = true) =>
        [
            $"--Cameras:Items:{i}:Id={id}", $"--Cameras:Items:{i}:DisplayName={id}", $"--Cameras:Items:{i}:StreamPath={id}",
            $"--Cameras:Items:{i}:Enabled={enabled}", $"--Cameras:Items:{i}:SourceUrl=rtsp://127.0.0.1:1/{id}",
        ];
        // Note: appsettings.json already defines cam01..cam03 at indexes 0..2; override those and add ours after them.
        string[] Overrides(params string[] ids) => [..Enumerable.Range(0, 3).SelectMany(i => new[] { $"--Cameras:Items:{i}:Enabled=false" }),
            ..ids.Select((id, k) => Cam(3 + k, id)).SelectMany(a => a)];

        // Backend run 1: two cameras.
        var app1 = EagleEyesHost.Build([.. Args(), .. Overrides("alpha", "beta")]);
        await app1.StartAsync(Ct);
        await Eventually(async () => (await client.ListConfiguredPathsAsync(Ct)).Select(p => p.Name).Order().SequenceEqual(["alpha", "beta"]), 10, "alpha and beta paths");
        await app1.StopAsync(Ct); await app1.DisposeAsync();

        // The camera "beta" is removed from configuration while the backend is down; MediaMTX still has its path.
        Assert.Contains(await client.ListConfiguredPathsAsync(Ct), p => p.Name == "beta");

        // Backend run 2: only alpha. Startup reconcile must delete the orphan beta.
        var app2 = EagleEyesHost.Build([.. Args(), .. Overrides("alpha")]);
        await app2.StartAsync(Ct);
        await Eventually(async () => (await client.ListConfiguredPathsAsync(Ct)).Select(p => p.Name).SequenceEqual(["alpha"]), 10, "beta orphan removed");
        await app2.StopAsync(Ct); await app2.DisposeAsync();
    }

    [Fact]
    public async Task Media_health_endpoint_returns_503_when_MediaMTX_is_down_and_200_when_up()
    {
        await using var mtx = await MediaMtxProcess.StartAsync(DeployConfig);
        var app = EagleEyesHost.Build(["--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            "--MediaServer:ReconcileEnabled=false", $"--MediaServer:ApiBaseUrl={mtx.ApiBase}"]);
        await app.StartAsync(Ct);
        var addresses = app.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.ToList();
        using var http = new HttpClient { BaseAddress = new Uri(addresses[1]) };
        var up = await http.GetAsync("/health/media", Ct);
        Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        Assert.True((bool)JsonNode.Parse(await up.Content.ReadAsStringAsync(Ct))!["reachable"]!);
        await app.StopAsync(Ct); await app.DisposeAsync();

        var app2 = EagleEyesHost.Build(["--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            "--MediaServer:ReconcileEnabled=false", $"--MediaServer:ApiBaseUrl=http://127.0.0.1:{Prereq.FreePort()}/"]);
        await app2.StartAsync(Ct);
        var a2 = app2.Services.GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!.Addresses.ToList();
        using var http2 = new HttpClient { BaseAddress = new Uri(a2[1]) };
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await http2.GetAsync("/health/media", Ct)).StatusCode);
        await app2.StopAsync(Ct); await app2.DisposeAsync();
    }

    private static string FakeCameraConfig(string dir, int api, int rtsp)
    {
        var path = Path.Combine(dir, "fakecam.yml");
        File.WriteAllText(path, $$"""
            api: yes
            apiAddress: 127.0.0.1:{{api}}
            rtspAddress: 127.0.0.1:{{rtsp}}
            rtspTransports: [tcp]
            rtmp: no
            hls: no
            webrtc: no
            srt: no
            moq: no
            authMethod: internal
            authInternalUsers:
              - user: {{FakeUser}}
                pass: {{FakePass}}
                permissions: [{action: publish}, {action: read}]
              - user: any
                ips: [127.0.0.1]
                permissions: [{action: api}]
            paths:
              all_others:
            """);
        return path;
    }

    [Fact]
    public async Task One_session_reaches_the_stand_in_camera_however_many_clients_watch_and_it_reconnects_after_the_source_returns()
    {
        // STAND-IN: the "camera" is a second MediaMTX that requires credentials and counts RTSP sessions,
        // fed by a looped ffmpeg publisher. This is NOT a real camera and NOT an unplug; it shows the mechanism only.
        var dir = Directory.CreateTempSubdirectory("fakecam-").FullName;
        var camApi = Prereq.FreePort(); var camRtsp = Prereq.FreePort();
        await using var camera = await MediaMtxProcess.StartAsync(FakeCameraConfig(dir, camApi, camRtsp), camApi, camRtsp);
        await using var mtx = await MediaMtxProcess.StartAsync(DeployConfig);
        var client = ClientFor(mtx);
        using var camHttp = new HttpClient { BaseAddress = camera.ApiBase };

        async Task<int> CameraSessions() => (int)JsonNode.Parse(await camHttp.GetStringAsync("v3/rtspsessions/list", Ct))!["itemCount"]!;
        async Task<bool> OurPathReady() => (await client.ListPathsAsync(Ct)).Any(p => p.Name == "lobby" && p.Ready);

        var publishUrl = $"rtsp://{FakeUser}:{FakePass}@127.0.0.1:{camRtsp}/stream1";
        var publisher = FfmpegProcess.Publish(publishUrl);
        try
        {
            // The credentials reach MediaMTX only through the same configuration keys production uses.
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["CameraCredentials:lobby:Username"] = FakeUser, ["CameraCredentials:lobby:Password"] = FakePass,
            }).Build();
            var reconciler = ReconcilerFor(client, config,
                new CameraInfo("lobby", "Lobby", "lobby", true, new Uri($"rtsp://127.0.0.1:{camRtsp}/stream1"), SourceOnDemand: false));
            await Eventually(async () => (await camHttp.GetStringAsync("v3/paths/list", Ct)).Contains("\"ready\":true"), 15, "publisher visible on stand-in camera");
            await reconciler.ReconcileAsync(Ct);
            await Eventually(OurPathReady, 15, "our path ready");

            // Publisher is one session; MediaMTX's puller is a second. Baseline = sessions with zero clients.
            var baseline = await CameraSessions();
            using var r1 = FfmpegProcess.Read($"{mtx.RtspBase}/lobby", 12);
            using var r2 = FfmpegProcess.Read($"{mtx.RtspBase}/lobby", 12);
            using var r3 = FfmpegProcess.Read($"{mtx.RtspBase}/lobby", 12);
            using var mtxHttp = new HttpClient { BaseAddress = mtx.ApiBase };
            await Eventually(async () => (int)JsonNode.Parse(await mtxHttp.GetStringAsync("v3/rtspsessions/list", Ct))!["itemCount"]! >= 3, 10, "three client sessions on MediaMTX");
            await Task.Delay(2000, Ct);
            var withClients = await CameraSessions();
            Assert.Equal(baseline, withClients);
            Assert.Equal(2, withClients); // 1 publisher + exactly 1 session from MediaMTX's puller, with 3 clients attached

            // Reconnect: stop the source ("unplug"), wait for our path to go not-ready, restart it, no backend involvement.
            r1.Kill(); r2.Kill(); r3.Kill();
            publisher.Kill();
            await Eventually(async () => !await OurPathReady(), 15, "our path to go not ready after source stopped");
            publisher = FfmpegProcess.Publish(publishUrl);
            await Eventually(OurPathReady, 30, "our path to become ready again without reconcile or restart");
        }
        finally
        {
            publisher.Dispose();
        }
    }

    [Fact]
    public void Committed_files_contain_no_credentials_in_urls_or_password_values()
    {
        var root = Prereq.RepoRoot();
        var files = new[] { Path.Combine(root, "backend", "EagleEyes.Service", "appsettings.json") }
            .Concat(Directory.EnumerateFiles(Path.Combine(root, "deploy", "mediamtx"), "*", SearchOption.AllDirectories));
        foreach (var file in files)
        {
            var text = File.ReadAllText(file);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, @"rtsps?://[^/\s""']*@"), $"{file} has user-info in an RTSP URL");
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(text, @"(?im)^[ \t]*""?(pass|password|username)""?[ \t]*[:=][ \t]*""?[^\s""',]+"), $"{file} sets a credential-shaped value");
        }
    }

    [Fact]
    public void Desired_paths_reject_user_info_in_SourceUrl_and_compose_credentials_from_configuration()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["CameraCredentials:ok:Username"] = "u s", ["CameraCredentials:ok:Password"] = "p@ss:/",
        }).Build();
        var (paths, problems) = DesiredPaths.Build(
        [
            new CameraInfo("ok", "Ok", "ok", true, new Uri("rtsp://10.0.0.5/s1")),
            new CameraInfo("bad", "Bad", "bad", true, new Uri("rtsp://someone:secret@10.0.0.6/s1")),
        ], config);

        var ok = Assert.Single(paths);
        Assert.Equal("rtsp://u%20s:p%40ss%3A%2F@10.0.0.5/s1", ok.Source.OriginalString);
        var problem = Assert.Single(problems);
        Assert.DoesNotContain("someone", problem);
        Assert.DoesNotContain(":secret@", problem);
    }
}
