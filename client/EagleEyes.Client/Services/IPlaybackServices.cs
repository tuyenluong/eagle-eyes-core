using EagleEyes.Client.Core.Playback;

namespace EagleEyes.Client.Services;

/// <summary>Live and replayed alarms. Implementations are the only code allowed to touch generated gRPC types.</summary>
public interface IAlarmFeed
{
    /// <summary>Streams alarms after <paramref name="resumeAfter"/> (0 = live only) until cancelled or the stream breaks.</summary>
    IAsyncEnumerable<AlarmEntry> StreamAsync(ulong resumeAfter, CancellationToken cancellationToken);
}

/// <summary>Recorded segments of a camera in a time window, plus the server's 404 reason if it gave one.</summary>
public sealed record ClipLookup(IReadOnlyList<RecordedSegment> Segments, string? ServerReason = null);

/// <summary>Source of recorded segments. The registered implementation is GrpcPlaybackClipSource.</summary>
public interface IPlaybackClipSource
{
    Task<ClipLookup> GetSegmentsAsync(string cameraId, TimeRange window, CancellationToken cancellationToken);
}

/// <summary>Stub: never yields an alarm.</summary>
public sealed class NullAlarmFeed : IAlarmFeed
{
    public async IAsyncEnumerable<AlarmEntry> StreamAsync(ulong resumeAfter,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        yield break;
    }
}

/// <summary>Stub, kept for tests and design time: reports no segments, so every alarm opens as "no footage".</summary>
public sealed class NullPlaybackClipSource : IPlaybackClipSource
{
    public Task<ClipLookup> GetSegmentsAsync(string cameraId, TimeRange window, CancellationToken cancellationToken) =>
        Task.FromResult(new ClipLookup([]));
}
