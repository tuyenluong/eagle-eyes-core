using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using Grpc.Core;
using EagleEyes.Service;
using Grpc.Net.Client;
using EagleEyes.Service.Cameras;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests;

/// <summary>Starts the real host on a free localhost port (Kestrel) and talks to it over the wire.</summary>
public sealed class CameraServiceTests : IAsyncLifetime
{
    private WebApplication _app = null!;
    private string _grpcUrl = null!;
    private string _healthUrl = null!;

    private sealed class FakeSource : ICameraSource
    {
        public Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CameraInfo>>(
            [
                new CameraInfo("a", "Alpha", "pa", true),
                new CameraInfo("b", "Beta", "pb", false),
            ]);
    }

    private async Task StartAsync(Action<IServiceCollection>? configure = null)
    {
        // Port 0 = pick a free port; everything else comes from the real appsettings.json.
        // Plaintext HTTP/2 (gRPC) and HTTP/1.1 cannot share one port, hence two endpoints.
        _app = EagleEyesHost.Build(
            ["--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0", "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0", "--MediaServer:ReconcileEnabled=false"],
            configure);
        await _app.StartAsync();
        var server = _app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()!.Addresses.ToList();
        // Addresses come back in configured order: Grpc, then Health.
        _grpcUrl = addresses[0];
        _healthUrl = addresses[1];
    }

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task ListCameras_maps_source_fields_correctly()
    {
        await StartAsync(s => s.AddSingleton<ICameraSource, FakeSource>());
        using var channel = GrpcChannel.ForAddress(_grpcUrl);
        var client = new CameraService.CameraServiceClient(channel);

        var response = await client.ListCamerasAsync(new ListCamerasRequest { SchemaVersion = EventSchema.CurrentVersion }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(2, response.Cameras.Count);
        Assert.Equal(new Camera { Id = "a", DisplayName = "Alpha", StreamPath = "pa", Enabled = true, RecordingMode = RecordingModeValue.Vms }, response.Cameras[0]);
        Assert.Equal(new Camera { Id = "b", DisplayName = "Beta", StreamPath = "pb", Enabled = false, RecordingMode = RecordingModeValue.Vms }, response.Cameras[1]);
    }

    [Fact]
    public async Task ListCameras_returns_exactly_the_cameras_in_appsettings()
    {
        await StartAsync();
        using var channel = GrpcChannel.ForAddress(_grpcUrl);
        var client = new CameraService.CameraServiceClient(channel);

        var response = await client.ListCamerasAsync(new ListCamerasRequest { SchemaVersion = EventSchema.CurrentVersion }, cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(
            [
                new Camera { Id = "cam01", DisplayName = "Front Door", StreamPath = "cam01", Enabled = true, RecordingMode = RecordingModeValue.Vms },
                new Camera { Id = "cam02", DisplayName = "Parking Lot", StreamPath = "cam02", Enabled = true, RecordingMode = RecordingModeValue.Vms },
                new Camera { Id = "cam03", DisplayName = "Warehouse", StreamPath = "cam03", Enabled = false, RecordingMode = RecordingModeValue.Vms },
            ],
            response.Cameras);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(99u)]
    public async Task ListCameras_refuses_an_unsupported_version(uint version)
    {
        await StartAsync(s => s.AddSingleton<ICameraSource, FakeSource>());
        using var channel = GrpcChannel.ForAddress(_grpcUrl);
        var client = new CameraService.CameraServiceClient(channel);

        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.ListCamerasAsync(new ListCamerasRequest { SchemaVersion = version }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
        Assert.Contains($"schema_version {version}", ex.Status.Detail);
        Assert.Contains($"{EventSchema.CurrentVersion}", ex.Status.Detail);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(99u)]
    public async Task GetConfig_refuses_an_unsupported_version(uint version)
    {
        await StartAsync();
        using var channel = GrpcChannel.ForAddress(_grpcUrl);
        var client = new VmsService.VmsServiceClient(channel);

        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.GetConfigAsync(new GetConfigRequest { SchemaVersion = version }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.FailedPrecondition, ex.StatusCode);
        Assert.Contains($"schema_version {version}", ex.Status.Detail);
    }

    [Fact]
    public async Task GetConfig_with_the_right_version_is_still_unimplemented()
    {
        await StartAsync();
        using var channel = GrpcChannel.ForAddress(_grpcUrl);
        var client = new VmsService.VmsServiceClient(channel);

        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await client.GetConfigAsync(new GetConfigRequest { SchemaVersion = EventSchema.CurrentVersion }, cancellationToken: TestContext.Current.CancellationToken));

        Assert.Equal(StatusCode.Unimplemented, ex.StatusCode);
    }

    [Fact]
    public async Task Health_still_returns_ok()
    {
        await StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(_healthUrl) };

        var body = await http.GetStringAsync("/health", TestContext.Current.CancellationToken);

        Assert.Equal("""{"status":"ok"}""", body);
    }
}
