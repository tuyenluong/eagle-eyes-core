using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using EagleEyes.Service.Playback;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Service.Events;

/// <summary>
/// gRPC adapter for VmsService (seam S12). StreamEvents is the event feed with cursor catch-up; see
/// "Event stream catch-up" in backend/EagleEyes.Contracts/Protos/README.md. GetConfig checks the
/// version, then is not implemented here (base class answers UNIMPLEMENTED); it belongs to another slice.
/// </summary>
public sealed class VmsGrpcService(
    EventStore store,
    EventBroadcaster broadcaster,
    DbContextOptions<EagleEyesDbContext> dbOptions,
    ILogger<VmsGrpcService> logger)
    : VmsService.VmsServiceBase
{
    /// <summary>Rows read from the store per catch-up page.</summary>
    internal const int ReplayPageSize = 500;

    // Field names as the caller sees them, taken from the generated descriptor so the messages
    // follow the contract instead of restating it.
    private static readonly string ResumeAfterField =
        StreamEventsRequest.Descriptor.FindFieldByNumber(StreamEventsRequest.ResumeAfterFieldNumber).Name;

    /// <inheritdoc />
    public override Task<GetConfigResponse> GetConfig(GetConfigRequest request, ServerCallContext context)
    {
        SchemaVersionGate.Require(request.SchemaVersion);
        return base.GetConfig(request, context); // UNIMPLEMENTED until the config slice lands
    }

    /// <summary>Longest window ListSegments accepts.</summary>
    internal static readonly TimeSpan MaxSegmentWindow = TimeSpan.FromHours(24);

    /// <inheritdoc />
    public override async Task<ListSegmentsResponse> ListSegments(ListSegmentsRequest request, ServerCallContext context)
    {
        SchemaVersionGate.Require(request.SchemaVersion);
        if (request.From is null || request.To is null)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "from and to are required."));
        }

        var from = request.From.ToDateTimeOffset();
        var to = request.To.ToDateTimeOffset();
        if (from >= to)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "from must be before to."));
        }

        if (to - from > MaxSegmentWindow)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument,
                $"The window is longer than the {MaxSegmentWindow.TotalHours:0} hour maximum."));
        }

        var ct = context.CancellationToken;
        await using var db = new EagleEyesDbContext(dbOptions);
        if (!await db.Cameras.AsNoTracking().AnyAsync(c => c.CameraId == request.CameraId, ct))
        {
            throw new RpcException(new Status(StatusCode.NotFound, $"No camera with id '{request.CameraId}'."));
        }

        var rows = await SegmentIndex.Overlapping(db, request.CameraId, from, to).ToListAsync(ct);
        var response = new ListSegmentsResponse();
        foreach (var r in rows)
        {
            response.Segments.Add(new SegmentInfo
            {
                SegmentId = r.RecordingSegmentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Start = Timestamp.FromDateTimeOffset(r.StartedAt.ToUniversalTime()),
                End = Timestamp.FromDateTimeOffset(r.EndedAt!.Value.ToUniversalTime()),
            });
        }

        return response;
    }

    /// <inheritdoc />
    public override async Task StreamEvents(
        StreamEventsRequest request,
        IServerStreamWriter<StreamedEvent> responseStream,
        ServerCallContext context)
    {
        SchemaVersionGate.Require(request.SchemaVersion);

        var ct = context.CancellationToken;

        // Subscribe to the live feed FIRST, then replay from the store. Anything committed after the
        // subscription is in the live buffer; anything committed before it is in the store. The two
        // overlap, never gap; the overlap is removed by skipping cursors already sent.
        using var subscription = broadcaster.Subscribe();

        // Headers go out once the subscription exists, so a client awaiting ResponseHeadersAsync knows
        // that nothing committed from now on can be missed.
        await context.WriteResponseHeadersAsync(new Metadata());

        var last = request.ResumeAfter;
        if (last > 0)
        {
            while (true)
            {
                var page = await store.ReadAfterAsync((long)last, ReplayPageSize, ct);
                foreach (var item in page)
                {
                    await responseStream.WriteAsync(item, ct);
                    last = item.Cursor;
                }

                if (page.Count < ReplayPageSize)
                {
                    break;
                }
            }
        }

        try
        {
            await foreach (var item in subscription.Reader.ReadAllAsync(ct))
            {
                if (item.Cursor <= last)
                {
                    continue; // already sent by the replay
                }

                await responseStream.WriteAsync(item, ct);
                last = item.Cursor;
            }
        }
        catch (Exception) when (subscription.Overflowed)
        {
            logger.LogWarning(
                "Event stream subscriber fell behind its buffer and was cut off at cursor {Cursor}; it must reconnect with resume_after.",
                last);
            throw new RpcException(new Status(
                StatusCode.ResourceExhausted,
                $"subscriber fell behind the live event buffer; reconnect with {ResumeAfterField}={last} to catch up from the store."));
        }
    }
}
