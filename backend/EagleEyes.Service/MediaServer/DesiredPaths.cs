using EagleEyes.Core;
using EagleEyes.Service.Cameras;
using Microsoft.Extensions.Configuration;

namespace EagleEyes.Service.MediaServer;

/// <summary>What the configuration says MediaMTX should have for one camera.</summary>
/// <param name="Camera">Camera id used as path name.</param>
/// <param name="Source">Full RTSP URL including credentials. Never log this.</param>
/// <param name="SourceOnDemand">Pull only while read.</param>
public sealed record DesiredPath(CameraId Camera, Uri Source, bool SourceOnDemand);

/// <summary>
/// Turns cameras into desired paths. Credentials are read from the "CameraCredentials:{id}:Username|Password"
/// configuration keys, which come from environment variables or user-secrets, never from appsettings.json.
/// </summary>
public static class DesiredPaths
{
    /// <summary>Configuration section holding per-camera credentials.</summary>
    public const string CredentialsSection = "CameraCredentials";

    /// <summary>Computes desired paths and a list of human-readable problems (no secrets in them).</summary>
    public static (IReadOnlyList<DesiredPath> Paths, IReadOnlyList<string> Problems) Build(
        IEnumerable<CameraInfo> cameras, IConfiguration configuration)
    {
        var paths = new List<DesiredPath>();
        var problems = new List<string>();
        foreach (var camera in cameras)
        {
            if (!camera.Enabled)
            {
                continue;
            }
            if (camera.SourceUrl is null)
            {
                problems.Add($"Camera '{camera.Id}' is enabled but has no SourceUrl; no path is created for it.");
                continue;
            }
            if (!camera.SourceUrl.IsAbsoluteUri || camera.SourceUrl.Scheme is not ("rtsp" or "rtsps") || !string.IsNullOrEmpty(camera.SourceUrl.UserInfo))
            {
                problems.Add($"Camera '{camera.Id}': SourceUrl must be an absolute rtsp(s) URL without user-info. Put credentials in {CredentialsSection}:{camera.Id}:Username/Password (environment or user-secrets).");
                continue;
            }

            var section = configuration.GetSection($"{CredentialsSection}:{camera.Id}");
            var user = section["Username"];
            var password = section["Password"];
            var source = camera.SourceUrl;
            if (!string.IsNullOrEmpty(user))
            {
                var builder = new UriBuilder(source)
                {
                    UserName = Uri.EscapeDataString(user),
                    Password = Uri.EscapeDataString(password ?? ""),
                };
                source = builder.Uri;
            }
            paths.Add(new DesiredPath(new CameraId(camera.StreamPath), source, camera.SourceOnDemand));
        }
        return (paths, problems);
    }
}
