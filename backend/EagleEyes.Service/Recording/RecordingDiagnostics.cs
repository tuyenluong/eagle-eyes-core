using EagleEyes.Core;

namespace EagleEyes.Service.Recording;

/// <summary>What one camera's supervisor knows about its recording, read-only.</summary>
/// <param name="Camera">The camera.</param>
/// <param name="Running">True while a recording process is alive.</param>
/// <param name="StartedUtc">When the current process started, or null when none runs.</param>
/// <param name="RestartCount">How many times a process was started again after the first start.</param>
/// <param name="LastFailure">Why the last process failed to start or exited, or null when none has.</param>
/// <param name="LastSegmentClosedUtc">When the last indexed segment ended, or null when none was indexed.</param>
public sealed record RecordingDiagnostics(
    CameraId Camera,
    bool Running,
    DateTimeOffset? StartedUtc,
    int RestartCount,
    string? LastFailure,
    DateTimeOffset? LastSegmentClosedUtc);

/// <summary>Read-only view of the recorder's supervisors, for the health endpoint.</summary>
public interface IRecordingDiagnostics
{
    /// <summary>One entry per camera the recorder has a supervisor for.</summary>
    IReadOnlyList<RecordingDiagnostics> GetDiagnostics();
}
