using System.Runtime.CompilerServices;
using EagleEyes.Client.Core.Playback;
using EagleEyes.Contracts.V1;
using Grpc.Core;

namespace EagleEyes.Client.Services;

/// <summary>
/// Maps VmsService.StreamEvents to alarm entries. An event with no bbox or no pts cannot be
/// placed on a frame (D16) and is skipped here; it is not an alarm row yet.
/// </summary>
public sealed class GrpcAlarmFeed(VmsService.VmsServiceClient client) : IAlarmFeed
{
    public async IAsyncEnumerable<AlarmEntry> StreamAsync(ulong resumeAfter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var call = client.StreamEvents(
            new StreamEventsRequest { SchemaVersion = 1, ResumeAfter = resumeAfter },
            cancellationToken: cancellationToken);
        await foreach (var streamed in call.ResponseStream.ReadAllAsync(cancellationToken))
        {
            var e = streamed.Event;
            if (e?.Bbox is null || e.Pts is null || e.TsUtc is null)
            {
                continue;
            }

            yield return new AlarmEntry(
                streamed.Cursor,
                e.CameraId,
                e.Class,
                e.TsUtc.ToDateTimeOffset(),
                new NormalizedBox(e.Bbox.Left, e.Bbox.Top, e.Bbox.Right, e.Bbox.Bottom),
                e.Pts.ToTimeSpan());
        }
    }
}
