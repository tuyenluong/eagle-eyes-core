using EagleEyes.Client.Models;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1; // The ONLY file in the client allowed to import this namespace.
using Grpc.Core;
using Microsoft.Extensions.Options;

namespace EagleEyes.Client.Services;

/// <summary>gRPC-backed camera catalog. Maps generated messages to <see cref="CameraInfo"/>.</summary>
public sealed class CameraCatalog(
    CameraService.CameraServiceClient client,
    IOptions<ClientSettings> settings) : ICameraCatalog
{
    public async Task<IReadOnlyList<CameraInfo>> ListCamerasAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddSeconds(settings.Value.RequestTimeoutSeconds);
        try
        {
            var response = await client.ListCamerasAsync(
                new ListCamerasRequest { SchemaVersion = EventSchema.CurrentVersion }, deadline: deadline, cancellationToken: cancellationToken);
            return response.Cameras
                .Select(c => new CameraInfo(c.Id, c.DisplayName, c.StreamPath, c.Enabled))
                .ToList();
        }
        catch (RpcException ex) when (ex.StatusCode != StatusCode.Cancelled || !cancellationToken.IsCancellationRequested)
        {
            throw new CatalogUnavailableException($"{ex.StatusCode}: {ex.Status.Detail}", ex);
        }
    }
}
