using EagleEyes.Client.Core.Playback;
using EagleEyes.Client.Models;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Options;

namespace EagleEyes.Client.Services;

/// <summary>
/// Maps VmsService.ListSegments to <see cref="RecordedSegment"/>. NOT_FOUND becomes the server reason
/// "unknown-camera"; any other failure is thrown as <see cref="RpcException"/> for the caller to show.
/// The server refuses windows over 24 hours, so a longer request is asked for in 24 hour pieces.
/// </summary>
public sealed class GrpcPlaybackClipSource(
    VmsService.VmsServiceClient client,
    IOptions<ClientSettings> settings) : IPlaybackClipSource
{
    private static readonly TimeSpan MaxWindow = TimeSpan.FromHours(24);

    public async Task<ClipLookup> GetSegmentsAsync(string cameraId, TimeRange window, CancellationToken cancellationToken)
    {
        var segments = new Dictionary<string, RecordedSegment>();
        try
        {
            for (var from = window.Start; from < window.End; from += MaxWindow)
            {
                var to = from + MaxWindow < window.End ? from + MaxWindow : window.End;
                var response = await client.ListSegmentsAsync(
                    new ListSegmentsRequest
                    {
                        SchemaVersion = EventSchema.CurrentVersion,
                        CameraId = cameraId,
                        From = Timestamp.FromDateTimeOffset(from.ToUniversalTime()),
                        To = Timestamp.FromDateTimeOffset(to.ToUniversalTime()),
                    },
                    deadline: DateTime.UtcNow.AddSeconds(settings.Value.RequestTimeoutSeconds),
                    cancellationToken: cancellationToken);
                foreach (var s in response.Segments)
                {
                    if (s.Start is not null && s.End is not null &&
                        SegmentMapping.ToRecordedSegment(s.SegmentId, s.Start.ToDateTimeOffset(), s.End.ToDateTimeOffset()) is { } mapped)
                    {
                        segments[mapped.Id] = mapped; // a segment spanning two pieces arrives twice
                    }
                }
            }
        }
        catch (RpcException ex) when (ex.StatusCode == StatusCode.NotFound)
        {
            return new ClipLookup([], "unknown-camera");
        }

        return new ClipLookup(segments.Values.OrderBy(s => s.Range.Start).ToList());
    }
}
