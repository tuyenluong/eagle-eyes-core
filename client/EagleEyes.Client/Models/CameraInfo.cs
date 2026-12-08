namespace EagleEyes.Client.Models;

/// <summary>A camera as the client sees it. Plain record: no gRPC or generated types.</summary>
public sealed record CameraInfo(string Id, string DisplayName, string StreamPath, bool Enabled);
