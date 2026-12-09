namespace EagleEyes.Service.Cameras;

/// <summary>Options bound from the "Cameras" section of appsettings.json.</summary>
public sealed class CameraOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Cameras";

    /// <summary>"Configuration" (default): cameras come from <see cref="Items"/>. "Database": cameras live in the database and can be added and removed over gRPC.</summary>
    public string Source { get; set; } = ConfigurationSource;

    /// <summary>Value of <see cref="Source"/> that reads <see cref="Items"/>.</summary>
    public const string ConfigurationSource = "Configuration";

    /// <summary>Value of <see cref="Source"/> that uses the database.</summary>
    public const string DatabaseSource = "Database";

    /// <summary>The configured cameras.</summary>
    public List<CameraEntry> Items { get; set; } = [];
}

/// <summary>One configured camera.</summary>
public sealed class CameraEntry
{
    /// <summary>Stable camera identifier.</summary>
    public string Id { get; set; } = "";

    /// <summary>Human-readable name.</summary>
    public string DisplayName { get; set; } = "";

    /// <summary>Media server path, for example "cam01".</summary>
    public string StreamPath { get; set; } = "";

    /// <summary>Whether the camera is active.</summary>
    public bool Enabled { get; set; }

    /// <summary>RTSP URL on the camera without credentials, for example rtsp://host/stream1. Credentials come from CameraCredentials:{Id}:Username/Password.</summary>
    public string? SourceUrl { get; set; }

    /// <summary>Pull only while something reads the path. Leave false for streams that are recorded.</summary>
    public bool SourceOnDemand { get; set; }
}
