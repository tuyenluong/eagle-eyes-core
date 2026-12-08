namespace EagleEyes.Service.Cameras;

/// <summary>Options bound from the "Cameras" section of appsettings.json.</summary>
public sealed class CameraOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Cameras";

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
}
