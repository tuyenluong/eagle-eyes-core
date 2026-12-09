using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EagleEyes.Service.Tests;

/// <summary>VmsService.ListSegments over a real gRPC client against the real host and a real SQLite file.</summary>
public sealed class ListSegmentsTests : IAsyncLifetime
{
    private const string Cam = "cam-1";
    private static readonly DateTimeOffset T0 = new(2026, 12, 8, 10, 0, 0, TimeSpan.Zero);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("eagleeyes-listseg-");
    private DbContextOptions<EagleEyesDbContext> _db = null!;
    private WebApplication _app = null!;
    private GrpcChannel _channel = null!;
    private VmsService.VmsServiceClient _client = null!;

    public async ValueTask InitializeAsync()
    {
        var dbPath = Path.Combine(_temp.FullName, "vms.db");
        _db = EagleEyesDb.Options(dbPath);
        await using (var db = new EagleEyesDbContext(_db))
        {
            await db.Database.MigrateAsync(Ct);
            db.Sites.Add(new Site { SiteId = "site-test", Name = "Test Site", CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Data.Camera { CameraId = Cam, SiteId = "site-test", Name = Cam, CreatedAt = DateTimeOffset.UtcNow });
            db.Cameras.Add(new Data.Camera { CameraId = "cam-2", SiteId = "site-test", Name = "cam-2", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync(Ct);
        }

        _app = EagleEyesHost.Build(
        [
            "--Kestrel:Endpoints:Grpc:Url=http://127.0.0.1:0",
            "--Kestrel:Endpoints:Health:Url=http://127.0.0.1:0",
            "--MediaServer:ReconcileEnabled=false",
            "--EventBus:Enabled=false",
            $"--EventBus:DatabasePath={dbPath}",
        ]);
        await _app.StartAsync(Ct);
        var url = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _channel = GrpcChannel.ForAddress(url);
        _client = new VmsService.VmsServiceClient(_channel);
    }

    public async ValueTask DisposeAsync()
    {
        _channel?.Dispose();
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try { _temp.Delete(recursive: true); } catch (IOException) { }
    }

    private async Task Add(int startMin, int? endMin, string camera = Cam)
    {
        await using var db = new EagleEyesDbContext(_db);
        db.RecordingSegments.Add(new RecordingSegment
        {
            CameraId = camera,
            Path = $"/x/{camera}/{startMin}.ts",
            StartedAt = T0.AddMinutes(startMin),
            EndedAt = endMin is null ? null : T0.AddMinutes(endMin.Value),
        });
        await db.SaveChangesAsync(Ct);
    }

    private async Task<List<SegmentInfo>> List(int fromMin, int toMin, string camera = Cam)
    {
        var r = await _client.ListSegmentsAsync(Request(T0.AddMinutes(fromMin), T0.AddMinutes(toMin), camera), cancellationToken: Ct);
        return [.. r.Segments];
    }

    private static ListSegmentsRequest Request(DateTimeOffset from, DateTimeOffset to, string camera = Cam) => new()
    {
        SchemaVersion = EventSchema.CurrentVersion,
        CameraId = camera,
        From = Timestamp.FromDateTimeOffset(from),
        To = Timestamp.FromDateTimeOffset(to),
    };

    [Fact]
    public async Task A_segment_straddling_the_window_start_is_listed_with_its_times()
    {
        await Add(0, 10);
        var list = await List(5, 20);
        var s = Assert.Single(list);
        Assert.Equal(T0, s.Start.ToDateTimeOffset());
        Assert.Equal(T0.AddMinutes(10), s.End.ToDateTimeOffset());
        Assert.False(string.IsNullOrEmpty(s.SegmentId));
    }

    [Fact]
    public async Task A_segment_straddling_the_window_end_is_listed()
    {
        await Add(10, 20);
        Assert.Single(await List(0, 15));
    }

    [Fact]
    public async Task A_segment_ending_exactly_at_the_window_start_is_not_listed()
    {
        await Add(0, 10);
        Assert.Empty(await List(10, 20));
    }

    [Fact]
    public async Task A_segment_starting_exactly_at_the_window_end_is_not_listed()
    {
        await Add(20, 30);
        Assert.Empty(await List(10, 20));
    }

    [Fact]
    public async Task A_gap_between_segments_lists_only_the_segments_that_overlap()
    {
        await Add(0, 5);
        await Add(10, 15);
        Assert.Empty(await List(6, 9));
        Assert.Equal(2, (await List(0, 20)).Count);
    }

    [Fact]
    public async Task A_segment_still_being_written_and_other_cameras_are_not_listed()
    {
        await Add(0, null);
        await Add(0, 10, "cam-2");
        Assert.Empty(await List(0, 20));
    }

    [Fact]
    public async Task Segments_come_back_ordered_by_start_ascending()
    {
        await Add(20, 30);
        await Add(0, 10);
        await Add(10, 20);
        var list = await List(0, 60);
        Assert.Equal([T0, T0.AddMinutes(10), T0.AddMinutes(20)], list.Select(s => s.Start.ToDateTimeOffset()).ToArray());
    }

    [Fact]
    public async Task An_unknown_camera_is_not_found()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await List(0, 10, "nope"));
        Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }

    [Theory]
    [InlineData(10, 10)]
    [InlineData(20, 10)]
    public async Task From_not_before_to_is_invalid(int fromMin, int toMin)
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await List(fromMin, toMin));
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }

    [Fact]
    public async Task A_window_over_24_hours_is_invalid_and_exactly_24_hours_is_allowed()
    {
        var over = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ListSegmentsAsync(Request(T0, T0.AddHours(24).AddSeconds(1)), cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, over.StatusCode);

        var ok = await _client.ListSegmentsAsync(Request(T0, T0.AddHours(24)), cancellationToken: Ct);
        Assert.Empty(ok.Segments);
    }

    [Fact]
    public async Task A_missing_bound_is_invalid()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () =>
            await _client.ListSegmentsAsync(new ListSegmentsRequest { SchemaVersion = EventSchema.CurrentVersion, CameraId = Cam }, cancellationToken: Ct));
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }
}
