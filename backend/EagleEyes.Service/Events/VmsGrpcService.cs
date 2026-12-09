using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using Grpc.Core;

namespace EagleEyes.Service.Events;

/// <summary>
/// gRPC adapter for VmsService (seam S12). StreamEvents is the event feed with cursor catch-up; see
/// "Event stream catch-up" in backend/EagleEyes.Contracts/Protos/README.md. GetConfig is not
/// implemented here (base class answers UNIMPLEMENTED); it belongs to another slice.
/// </summary>
public sealed class VmsGrpcService(EventStore store, EventBroadcaster broadcaster, ILogger<VmsGrpcService> logger)
    : VmsService.VmsServiceBase
{
    /// <summary>Rows read from the store per catch-up page.</summary>
    internal const int ReplayPageSize = 500;

    // Field names as the caller sees them, taken from the generated descriptor so the messages
    // follow the contract instead of restating it.
    private static readonly string SchemaVersionField =
        StreamEventsRequest.Descriptor.FindFieldByNumber(StreamEventsRequest.SchemaVersionFieldNumber).Name;
    private static readonly string ResumeAfterField =
        StreamEventsRequest.Descriptor.FindFieldByNumber(StreamEventsRequest.ResumeAfterFieldNumber).Name;

    /// <inheritdoc />
    public override async Task StreamEvents(
        StreamEventsRequest request,
        IServerStreamWriter<StreamedEvent> responseStream,
        ServerCallContext context)
    {
        if (!EventSchema.IsSupported(request.SchemaVersion))
        {
            throw new RpcException(new Status(
                StatusCode.FailedPrecondition,
                $"{SchemaVersionField} {request.SchemaVersion} is not supported; this server streams {SchemaVersionField} " +
                $"{string.Join(", ", EventSchema.SupportedVersions.Order())}."));
        }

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
