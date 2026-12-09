namespace EagleEyes.Core;

/// <summary>Where a camera's footage is recorded: by the VMS, by the camera's NVR, or by both.</summary>
public enum RecordingMode
{
    /// <summary>Recorded by the VMS only.</summary>
    VMS = 0,
    /// <summary>Recorded by the NVR only.</summary>
    NVR = 1,
    /// <summary>Recorded by both the VMS and the NVR.</summary>
    Hybrid = 2,
}

/// <summary>Resolves the recording mode a camera actually runs with.</summary>
public static class RecordingModes
{
    /// <summary>The mode when neither a camera override nor a site default is set.</summary>
    public const RecordingMode Fallback = RecordingMode.VMS;

    /// <summary>The camera override wins, else the site default, else <see cref="Fallback"/>.</summary>
    public static RecordingMode Effective(RecordingMode? cameraOverride, RecordingMode? siteDefault) =>
        cameraOverride ?? siteDefault ?? Fallback;
}
