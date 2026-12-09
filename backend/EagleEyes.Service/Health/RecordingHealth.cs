using EagleEyes.Service.Cameras;
using EagleEyes.Service.Recording;

namespace EagleEyes.Service.Health;

/// <summary>One camera's line in the recording health report.</summary>
public sealed record CameraRecordingHealth(
    string Camera,
    string State,
    DateTimeOffset? StartedUtc,
    int RestartCount,
    string? LastFailure,
    DateTimeOffset? LastSegmentClosedUtc);

/// <summary>The recording health report.</summary>
public sealed record RecordingHealthReport(
    bool RecordingEnabled,
    bool AllRecording,
    string? Message,
    IReadOnlyList<CameraRecordingHealth> Cameras)
{
    /// <summary>200 when every enabled camera records, or when recording is switched off by configuration; otherwise 503.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int StatusCode => !RecordingEnabled || AllRecording ? 200 : 503;
}

/// <summary>Answers "is every enabled camera recording right now" from the recorder's supervisors.</summary>
public sealed class RecordingHealth
{
    /// <summary>State text of a camera whose recording process is alive.</summary>
    public const string RecordingState = "recording";

    private readonly bool _enabled;
    private readonly Func<IRecordingDiagnostics> _diagnostics;
    private readonly ICameraSource _cameras;

    /// <summary>Creates the check.</summary>
    /// <param name="enabled">The value of Recording:Enabled.</param>
    /// <param name="diagnostics">Resolves the recorder view; called only when <paramref name="enabled"/> is true, since resolving the recorder validates its options.</param>
    /// <param name="cameras">The configured cameras.</param>
    public RecordingHealth(bool enabled, Func<IRecordingDiagnostics> diagnostics, ICameraSource cameras)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        ArgumentNullException.ThrowIfNull(cameras);
        _enabled = enabled;
        _diagnostics = diagnostics;
        _cameras = cameras;
    }

    /// <summary>Builds the report.</summary>
    /// <param name="cancellationToken">Cancels the camera list read.</param>
    /// <returns>The report.</returns>
    public async Task<RecordingHealthReport> CheckAsync(CancellationToken cancellationToken)
    {
        if (!_enabled)
        {
            return new RecordingHealthReport(false, false, "Recording is switched off (Recording:Enabled is false); no camera is recorded.", []);
        }

        var cameras = await _cameras.ListAsync(cancellationToken).ConfigureAwait(false);
        var byCamera = _diagnostics().GetDiagnostics().ToDictionary(d => d.Camera.Value, StringComparer.Ordinal);

        var lines = new List<CameraRecordingHealth>();
        var all = true;
        foreach (var camera in cameras.OrderBy(c => c.Id, StringComparer.Ordinal))
        {
            if (!camera.Enabled)
            {
                lines.Add(new CameraRecordingHealth(camera.Id, "disabled", null, 0, null, null));
                continue;
            }

            if (!byCamera.TryGetValue(camera.Id, out var d))
            {
                all = false;
                lines.Add(new CameraRecordingHealth(camera.Id, "not started", null, 0, null, null));
                continue;
            }

            if (!d.Running) all = false;
            lines.Add(new CameraRecordingHealth(
                camera.Id, d.Running ? RecordingState : "not recording", d.StartedUtc, d.RestartCount, d.LastFailure, d.LastSegmentClosedUtc));
        }

        return new RecordingHealthReport(true, all, null, lines);
    }
}
