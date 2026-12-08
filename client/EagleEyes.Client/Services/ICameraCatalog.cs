using EagleEyes.Client.Models;

namespace EagleEyes.Client.Services;

/// <summary>Reads the camera list from the backend. Implementations are the only code allowed to
/// touch generated gRPC types.</summary>
public interface ICameraCatalog
{
    /// <exception cref="CatalogUnavailableException">The backend could not be reached or answered with an error.</exception>
    Task<IReadOnlyList<CameraInfo>> ListCamerasAsync(CancellationToken cancellationToken);
}

/// <summary>The backend call failed. Carries no gRPC types so callers stay transport-agnostic.</summary>
public sealed class CatalogUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);
