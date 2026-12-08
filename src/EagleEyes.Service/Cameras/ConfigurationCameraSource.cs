using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Cameras;

/// <summary>POC camera source backed by bound <see cref="CameraOptions"/>.</summary>
public sealed class ConfigurationCameraSource(IOptionsMonitor<CameraOptions> options) : ICameraSource
{
    /// <inheritdoc />
    public Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<CameraInfo> result = options.CurrentValue.Items
            .Select(c => new CameraInfo(c.Id, c.DisplayName, c.StreamPath, c.Enabled,
                Uri.TryCreate(c.SourceUrl, UriKind.Absolute, out var u) ? u : null, c.SourceOnDemand))
            .ToList();
        return Task.FromResult(result);
    }
}
