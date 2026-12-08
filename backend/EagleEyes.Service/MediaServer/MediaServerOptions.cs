namespace EagleEyes.Service.MediaServer;

/// <summary>Options bound from the "MediaServer" section of appsettings.json.</summary>
public sealed class MediaServerOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "MediaServer";

    /// <summary>Base address of the MediaMTX REST API. Must stay on loopback.</summary>
    public string ApiBaseUrl { get; set; } = "http://127.0.0.1:9997/";

    /// <summary>Whether the background reconcile loop runs.</summary>
    public bool ReconcileEnabled { get; set; } = true;

    /// <summary>How often the loop compares configuration with MediaMTX. This is also what repairs a MediaMTX restart.</summary>
    public TimeSpan ReconcileInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Per-request timeout for the REST API.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
