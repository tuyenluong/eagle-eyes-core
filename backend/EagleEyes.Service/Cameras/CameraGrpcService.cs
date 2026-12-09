using EagleEyes.Contracts.V1;
using Grpc.Core;

namespace EagleEyes.Service.Cameras;

/// <summary>gRPC adapter: maps <see cref="ICameraSource"/> onto the CameraService contract.</summary>
public sealed class CameraGrpcService(ICameraSource source, ILogger<CameraGrpcService> logger)
    : CameraService.CameraServiceBase
{
    /// <inheritdoc />
    public override async Task<ListCamerasResponse> ListCameras(ListCamerasRequest request, ServerCallContext context)
    {
        SchemaVersionGate.Require(request.SchemaVersion);
        var cameras = await source.ListAsync(context.CancellationToken);
        var response = new ListCamerasResponse();
        response.Cameras.AddRange(cameras.Select(c => new Camera
        {
            Id = c.Id,
            DisplayName = c.DisplayName,
            StreamPath = c.StreamPath,
            Enabled = c.Enabled,
        }));
        logger.LogInformation("ListCameras returned {Count} cameras", response.Cameras.Count);
        return response;
    }
}
