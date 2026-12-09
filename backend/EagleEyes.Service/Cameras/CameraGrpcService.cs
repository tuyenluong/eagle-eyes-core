using EagleEyes.Contracts.V1;
using System.Text.RegularExpressions;
using Grpc.Core;

namespace EagleEyes.Service.Cameras;

/// <summary>gRPC adapter: maps <see cref="ICameraSource"/> onto the CameraService contract.</summary>
public sealed class CameraGrpcService(ICameraSource source, IServiceProvider services, ILogger<CameraGrpcService> logger)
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

    private static readonly Regex IdPattern = new("^[a-z0-9][a-z0-9_-]{0,63}$", RegexOptions.CultureInvariant);
    private static readonly Regex PathPattern = new("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant);

    /// <inheritdoc />
    public override async Task<AddCameraResponse> AddCamera(AddCameraRequest request, ServerCallContext context)
    {
        SchemaVersionGate.Require(request.SchemaVersion);
        var store = RequireStore();
        if (!IdPattern.IsMatch(request.Id))
        {
            throw Invalid("id must be 1 to 64 characters: lower case letters, digits, '-' and '_', starting with a letter or digit.");
        }

        if (!PathPattern.IsMatch(request.StreamPath))
        {
            throw Invalid("stream_path must be 1 to 64 characters: letters, digits, '-' and '_'.");
        }

        Uri? sourceUrl = null;
        if (request.SourceUrl.Length > 0)
        {
            if (!Uri.TryCreate(request.SourceUrl, UriKind.Absolute, out sourceUrl)
                || (sourceUrl.Scheme != "rtsp" && sourceUrl.Scheme != "rtsps"))
            {
                throw Invalid("source_url must be an absolute rtsp:// or rtsps:// URL.");
            }

            if (sourceUrl.UserInfo.Length > 0 || request.SourceUrl.Contains('@', StringComparison.Ordinal))
            {
                throw Invalid("source_url must not contain credentials; they come from the environment or user secrets.");
            }
        }

        var name = string.IsNullOrWhiteSpace(request.DisplayName) ? request.Id : request.DisplayName.Trim();
        var info = new CameraInfo(request.Id, name, request.StreamPath, request.Enabled, sourceUrl);
        if (await store.AddAsync(info, context.CancellationToken) == CameraWriteResult.Duplicate)
        {
            throw new RpcException(new Status(StatusCode.AlreadyExists, "A camera with this id or stream_path already exists."));
        }

        logger.LogInformation("AddCamera added {CameraId}", info.Id);
        return new AddCameraResponse
        {
            Camera = new Camera { Id = info.Id, DisplayName = info.DisplayName, StreamPath = info.StreamPath, Enabled = info.Enabled },
        };
    }

    /// <inheritdoc />
    public override async Task<RemoveCameraResponse> RemoveCamera(RemoveCameraRequest request, ServerCallContext context)
    {
        SchemaVersionGate.Require(request.SchemaVersion);
        var store = RequireStore();
        if (string.IsNullOrWhiteSpace(request.Id))
        {
            throw Invalid("id must not be empty.");
        }

        if (await store.RemoveAsync(request.Id, context.CancellationToken) == CameraWriteResult.NotFound)
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"No camera with id '{request.Id}'."));
        }

        logger.LogInformation("RemoveCamera removed {CameraId}", request.Id);
        return new RemoveCameraResponse();
    }

    private ICameraStore RequireStore() =>
        services.GetService<ICameraStore>()
        ?? throw new RpcException(new Status(StatusCode.FailedPrecondition,
            "Cameras are read from configuration; set Cameras:Source=Database to add and remove cameras."));

    private static RpcException Invalid(string message) => new(new Status(StatusCode.InvalidArgument, message));
}
