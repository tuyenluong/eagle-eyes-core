using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests;

/// <summary>
/// CameraService.AddCamera and RemoveCamera over a real gRPC client, the real host and a real SQLite file.
/// See "Adding and removing cameras" in backend/EagleEyes.Contracts/Protos/README.md.
/// </summary>
public sealed class CameraManagementTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static uint V => EventSchema.CurrentVersion;

    private string _dir = null!;
    private string _dbPath = null!;
    private WebApplication _app = null!;
    private GrpcChannel _channel = null!;
    private CameraService.CameraServiceClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        _dir = Path.Combine(Path.GetTempPath(), "eagleeyes-cams-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_dir);
        _dbPath = Path.Combine(_dir, "vms.db");
        await using (var db = new EagleEyesDbContext(EagleEyesDb.Options(_dbPath)))
        {
            await db.Database.MigrateAsync(Ct);
        }

        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            "--MediaServer:ReconcileEnabled=false",
            "--EventBus:Enabled=false",
            $"--EventBus:DatabasePath={_dbPath}",
            "--Cameras:Source=Database",
        ]);
        await _app.StartAsync(Ct);
        var url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _channel = GrpcChannel.ForAddress(url);
        _client = new CameraService.CameraServiceClient(_channel);
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private AddCameraRequest Add(string id = "gate1", string path = "gate1", string url = "rtsp://192.0.2.10:554/main") =>
        new() { SchemaVersion = V, Id = id, DisplayName = "Gate 1", StreamPath = path, SourceUrl = url, Enabled = true };

    private async Task<IList<string>> ListIdsAsync() =>
        (await _client.ListCamerasAsync(new ListCamerasRequest { SchemaVersion = V }, cancellationToken: Ct)).Cameras.Select(c => c.Id).ToList();

    [Fact]
    public async Task Added_camera_is_listed()
    {
        var added = await _client.AddCameraAsync(Add(), cancellationToken: Ct);
        Assert.Equal("gate1", added.Camera.Id);

        var list = await _client.ListCamerasAsync(new ListCamerasRequest { SchemaVersion = V }, cancellationToken: Ct);
        Assert.Equal([new Contracts.V1.Camera { Id = "gate1", DisplayName = "Gate 1", StreamPath = "gate1", Enabled = true, RecordingMode = RecordingModeValue.Vms }], list.Cameras);
    }

    [Theory]
    [InlineData("gate1", "other")]
    [InlineData("other", "gate1")]
    public async Task Duplicate_id_or_stream_path_is_refused(string id, string path)
    {
        await _client.AddCameraAsync(Add(), cancellationToken: Ct);
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await _client.AddCameraAsync(Add(id, path), cancellationToken: Ct));
        Assert.Equal(StatusCode.AlreadyExists, ex.StatusCode);
    }

    [Theory]
    [InlineData("rtsp://userinfo:userinfo@192.0.2.10/main")]
    [InlineData("rtsp://userinfo@192.0.2.10/main")]
    [InlineData("http://192.0.2.10/main")]
    public async Task Credential_or_non_rtsp_url_is_refused(string url)
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await _client.AddCameraAsync(Add(url: url), cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
        Assert.Empty(await ListIdsAsync());
    }

    [Theory]
    [InlineData("", "p")]
    [InlineData("Bad Id", "p")]
    [InlineData("ok", "")]
    [InlineData("ok", "a/b")]
    public async Task Invalid_id_or_stream_path_is_refused(string id, string path)
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await _client.AddCameraAsync(Add(id, path), cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }

    [Fact]
    public async Task Removed_camera_is_no_longer_listed()
    {
        await _client.AddCameraAsync(Add(), cancellationToken: Ct);
        await _client.RemoveCameraAsync(new RemoveCameraRequest { SchemaVersion = V, Id = "gate1" }, cancellationToken: Ct);
        Assert.Empty(await ListIdsAsync());
    }

    [Fact]
    public async Task Remove_of_unknown_id_is_not_found()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.RemoveCameraAsync(new RemoveCameraRequest { SchemaVersion = V, Id = "nope" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task Remove_of_empty_id_is_invalid()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.RemoveCameraAsync(new RemoveCameraRequest { SchemaVersion = V, Id = "" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }

    [Fact]
    public async Task Remove_keeps_segments_and_events_of_the_camera()
    {
        await _client.AddCameraAsync(Add(), cancellationToken: Ct);
        await using (var db = new EagleEyesDbContext(EagleEyesDb.Options(_dbPath)))
        {
            var now = DateTimeOffset.UtcNow;
            db.RecordingSegments.Add(new RecordingSegment { CameraId = "gate1", Path = "gate1/a.mp4", StartedAt = now, SizeBytes = 10 });
            db.Events.Add(new Event
            {
                EventId = "evt-1", CameraId = "gate1", ModuleIdVersion = "m@1", EventClass = "person",
                TsUtc = now, ReceivedAt = now, SchemaVersion = V,
            });
            await db.SaveChangesAsync(Ct);
        }

        await _client.RemoveCameraAsync(new RemoveCameraRequest { SchemaVersion = V, Id = "gate1" }, cancellationToken: Ct);

        Assert.Empty(await ListIdsAsync());
        await using var check = new EagleEyesDbContext(EagleEyesDb.Options(_dbPath));
        Assert.Equal(1, await check.RecordingSegments.CountAsync(Ct));
        Assert.Equal(1, await check.Events.CountAsync(Ct));
        Assert.NotNull((await check.Cameras.SingleAsync(Ct)).RemovedAt);

        var again = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.RemoveCameraAsync(new RemoveCameraRequest { SchemaVersion = V, Id = "gate1" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.NotFound, again.StatusCode);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(99u)]
    public async Task Both_calls_refuse_an_unsupported_version(uint version)
    {
        var add = Add();
        add.SchemaVersion = version;
        var ex1 = await Assert.ThrowsAsync<RpcException>(async () => await _client.AddCameraAsync(add, cancellationToken: Ct));
        var ex2 = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.RemoveCameraAsync(new RemoveCameraRequest { SchemaVersion = version, Id = "gate1" }, cancellationToken: Ct));
        Assert.Equal(StatusCode.FailedPrecondition, ex1.StatusCode);
        Assert.Equal(StatusCode.FailedPrecondition, ex2.StatusCode);
    }
}
