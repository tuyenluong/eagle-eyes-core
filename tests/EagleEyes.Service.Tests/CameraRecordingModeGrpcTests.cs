using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using EagleEyes.Service.Cameras;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests;

/// <summary>Recording mode over CameraService: read on list, set and clear per camera, set per site.</summary>
public sealed class CameraRecordingModeGrpcTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static uint V => EventSchema.CurrentVersion;

    private string _dir = null!;
    private WebApplication _app = null!;
    private GrpcChannel _channel = null!;
    private CameraService.CameraServiceClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-modegrpc-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        var dbPath = Path.Combine(_dir, "vms.db");
        await using (var db = new EagleEyesDbContext(EagleEyesDb.Options(dbPath)))
        {
            await db.Database.MigrateAsync(Ct);
        }

        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            "--MediaServer:ReconcileEnabled=false",
            "--EventBus:Enabled=false",
            $"--EventBus:DatabasePath={dbPath}",
            "--Cameras:Source=Database",
        ]);
        await _app.StartAsync(Ct);
        var url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _channel = GrpcChannel.ForAddress(url);
        _client = new CameraService.CameraServiceClient(_channel);
        await _client.AddCameraAsync(new AddCameraRequest
        {
            SchemaVersion = V, Id = "gate1", StreamPath = "gate1", SourceUrl = "rtsp://192.0.2.10:554/main", Enabled = true,
        }, cancellationToken: Ct);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private async Task<EagleEyes.Contracts.V1.Camera> GetAsync() =>
        (await _client.ListCamerasAsync(new ListCamerasRequest { SchemaVersion = V }, cancellationToken: Ct)).Cameras.Single();

    [Fact]
    public async Task A_new_camera_is_vms_with_no_override()
    {
        var camera = await GetAsync();
        Assert.Equal(RecordingModeValue.Vms, camera.RecordingMode);
        Assert.Equal(RecordingModeValue.Unspecified, camera.RecordingModeOverride);
    }

    [Fact]
    public async Task Setting_and_clearing_the_override_is_listed_and_signals_a_camera_change()
    {
        var notifier = _app.Services.GetRequiredService<ICameraChangeNotifier>();
        var signals = 0;
        notifier.Changed += (_, _) => Interlocked.Increment(ref signals);

        await _client.SetCameraRecordingModeAsync(new SetCameraRecordingModeRequest
            { SchemaVersion = V, CameraId = "gate1", Mode = RecordingModeValue.Nvr }, cancellationToken: Ct);
        var camera = await GetAsync();
        Assert.Equal(RecordingModeValue.Nvr, camera.RecordingMode);
        Assert.Equal(RecordingModeValue.Nvr, camera.RecordingModeOverride);
        Assert.Equal(1, signals);

        await _client.SetCameraRecordingModeAsync(new SetCameraRecordingModeRequest
            { SchemaVersion = V, CameraId = "gate1", Mode = RecordingModeValue.Unspecified }, cancellationToken: Ct);
        camera = await GetAsync();
        Assert.Equal(RecordingModeValue.Vms, camera.RecordingMode);
        Assert.Equal(RecordingModeValue.Unspecified, camera.RecordingModeOverride);
        Assert.Equal(2, signals);
    }

    [Fact]
    public async Task Site_default_applies_to_cameras_without_an_override_and_signals_a_change()
    {
        var signals = 0;
        _app.Services.GetRequiredService<ICameraChangeNotifier>().Changed += (_, _) => Interlocked.Increment(ref signals);

        await _client.SetSiteRecordingModeAsync(new SetSiteRecordingModeRequest
            { SchemaVersion = V, SiteId = DatabaseCameraSource.DefaultSiteId, Mode = RecordingModeValue.Hybrid }, cancellationToken: Ct);

        var camera = await GetAsync();
        Assert.Equal(RecordingModeValue.Hybrid, camera.RecordingMode);
        Assert.Equal(RecordingModeValue.Unspecified, camera.RecordingModeOverride);
        Assert.Equal(1, signals);
    }

    [Fact]
    public async Task Errors_are_refused_with_the_right_status()
    {
        var unknownCamera = await Assert.ThrowsAsync<RpcException>(async () => await _client.SetCameraRecordingModeAsync(
            new SetCameraRecordingModeRequest { SchemaVersion = V, CameraId = "nope", Mode = RecordingModeValue.Vms }, cancellationToken: Ct));
        Assert.Equal(StatusCode.NotFound, unknownCamera.StatusCode);

        var unknownSite = await Assert.ThrowsAsync<RpcException>(async () => await _client.SetSiteRecordingModeAsync(
            new SetSiteRecordingModeRequest { SchemaVersion = V, SiteId = "nope", Mode = RecordingModeValue.Vms }, cancellationToken: Ct));
        Assert.Equal(StatusCode.NotFound, unknownSite.StatusCode);

        var unsetSite = await Assert.ThrowsAsync<RpcException>(async () => await _client.SetSiteRecordingModeAsync(
            new SetSiteRecordingModeRequest { SchemaVersion = V, SiteId = DatabaseCameraSource.DefaultSiteId }, cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, unsetSite.StatusCode);

        var noVersion = await Assert.ThrowsAsync<RpcException>(async () => await _client.SetCameraRecordingModeAsync(
            new SetCameraRecordingModeRequest { CameraId = "gate1", Mode = RecordingModeValue.Vms }, cancellationToken: Ct));
        Assert.Equal(StatusCode.FailedPrecondition, noVersion.StatusCode);
    }
}
