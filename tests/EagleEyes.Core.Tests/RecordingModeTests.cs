namespace EagleEyes.Core.Tests;

public sealed class RecordingModeTests
{
    [Theory]
    [InlineData(RecordingMode.NVR, RecordingMode.Hybrid, RecordingMode.NVR)]
    [InlineData(RecordingMode.VMS, RecordingMode.Hybrid, RecordingMode.VMS)]
    [InlineData(RecordingMode.Hybrid, null, RecordingMode.Hybrid)]
    [InlineData(null, RecordingMode.NVR, RecordingMode.NVR)]
    [InlineData(null, RecordingMode.Hybrid, RecordingMode.Hybrid)]
    [InlineData(null, null, RecordingMode.VMS)]
    public void Effective_is_override_then_site_default_then_VMS(RecordingMode? cameraOverride, RecordingMode? siteDefault, RecordingMode expected) =>
        Assert.Equal(expected, RecordingModes.Effective(cameraOverride, siteDefault));
}
