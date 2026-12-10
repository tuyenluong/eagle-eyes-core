using EagleEyes.Contracts.V1;

namespace EagleEyes.Service.Events;

/// <summary>
/// <c>POST /events/webhook</c>: seam S9w, the HTTP fallback for an AI server that cannot publish to
/// MQTT. One event per request, in the same canonical-JSON form as the MQTT payload, decoded by
/// <see cref="AiEventPayloadCodec"/> and handed to <see cref="EventIngestor"/>, so validation, dedupe
/// and storage are the MQTT path's own.
/// </summary>
/// <remarks>
/// Stored events are republished onto the bus (<see cref="WebhookRepublisher"/>). TLS-only and per-server bearer keys are in <see cref="WebhookAuth"/>. A snapshot may ride along as multipart/form-data (<see cref="WebhookSnapshotUpload"/>).
/// Until auth exists the endpoint is OFF by default (<c>EventWebhook:Enabled</c>, PROPOSAL: the card does
/// not name the flag) and, when off, the route is not mapped at all (404).
/// </remarks>
public static class WebhookEventEndpoint
{
    /// <summary>Configuration section that holds the flag.</summary>
    public const string SectionName = "EventWebhook";

    /// <summary>The route. PROPOSAL: the card does not fix a path.</summary>
    public const string Route = "/events/webhook";

    // PROPOSAL: a body cap so an unauthenticated caller cannot make us buffer without bound.
    private const int MaxBodyBytes = 64 * 1024;

    /// <summary>Maps the route when <c>EventWebhook:Enabled</c> is true; otherwise maps nothing.</summary>
    /// <param name="app">The route builder.</param>
    /// <param name="configuration">Where the flag is read.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IEndpointRouteBuilder MapWebhookEvents(this IEndpointRouteBuilder app, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.GetSection(SectionName).GetValue<bool>("Enabled"))
        {
            app.MapPost(Route, HandleAsync);
        }

        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpRequest request, IServiceProvider services, IConfiguration configuration, EventIngestor ingestor, WebhookRepublisher republisher, EventCounters counters, ILogger<EventIngestor> logger, CancellationToken ct)
    {
        var refusal = WebhookAuth.Check(request, configuration.GetSection(SectionName), counters);
        if (refusal is not null)
        {
            logger.LogWarning("Webhook request refused before decoding: {Reason}", refusal.Value.Result);
            return Reply(refusal.Value.Status, refusal.Value.Result, refusal.Value.Detail);
        }

        byte[]? payload;
        byte[]? snapshot = null;
        var snapshotType = "";
        if (WebhookSnapshotUpload.IsMultipart(request))
        {
            // PROPOSAL, not decided by the owner: multipart/form-data with parts "event" and optional "snapshot".
            var parsed = await WebhookSnapshotUpload.ReadAsync(request, MaxBodyBytes, ct);
            if (parsed.Event is null)
            {
                if (parsed.Status == StatusCodes.Status400BadRequest) counters.Record(EventOutcome.Unparseable);
                return Reply(parsed.Status, parsed.Result!, parsed.Detail);
            }

            payload = parsed.Event;
            snapshot = parsed.Snapshot;
            snapshotType = parsed.SnapshotContentType ?? "";
        }
        else
        {
            using var ms = new MemoryStream();
            var buffer = new byte[8192];
            int n;
            while ((n = await request.Body.ReadAsync(buffer, ct)) > 0)
            {
                if (ms.Length + n > MaxBodyBytes)
                {
                    return Reply(StatusCodes.Status413PayloadTooLarge, "too-large", "body exceeds the size cap");
                }

                ms.Write(buffer, 0, n);
            }

            payload = ms.ToArray();
        }

        if (!AiEventPayloadCodec.TryRead(payload, out var aiEvent, out var error))
        {
            counters.Record(EventOutcome.Unparseable);
            logger.LogWarning("Unreadable webhook body ({Bytes} bytes): {Error} Body begins: {Excerpt}", payload.Length, error, AiEventPayloadCodec.Excerpt(payload));
            return Reply(StatusCodes.Status400BadRequest, "unparseable", error);
        }

        // IngestAsync returns after the row is committed (or refused), so a 2xx below means stored.
        var outcome = await ingestor.IngestAsync(aiEvent, ct);
        return outcome switch
        {
            // A replay of a stored event is success: the AI's retry must stop.
            EventOutcome.Stored => await StoredAsync(aiEvent!, republisher, services, snapshot, snapshotType, logger, ct),
            EventOutcome.DuplicateIgnored => Reply(StatusCodes.Status200OK, "duplicate", null),
            // PROPOSAL: 4xx for what a retry cannot fix, 503 for what it might.
            EventOutcome.Rejected => Reply(StatusCodes.Status400BadRequest, "rejected", "the event failed validation; see the service log"),
            EventOutcome.DuplicateConflict => Reply(StatusCodes.Status409Conflict, "conflict", "event_id already stored with different content"),
            EventOutcome.StoreRefused => Reply(StatusCodes.Status422UnprocessableEntity, "refused", "the store refused the event (unknown camera_id?)"),
            _ => Reply(StatusCodes.Status503ServiceUnavailable, "store-failed", "try again"),
        };
    }

    // Proposal: republish after the commit and before the answer, so a test (and the AI) can rely on the
    // bus copy being out when the 2xx arrives. A broker failure is logged by the republisher and never
    // changes the answer: the row is stored.
    private static async Task<IResult> StoredAsync(
        AiEvent aiEvent, WebhookRepublisher republisher, IServiceProvider services, byte[]? snapshot, string snapshotType, ILogger logger, CancellationToken ct)
    {
        // The snapshot is written only for a newly stored event (never on duplicate, conflict or rejection).
        // PROPOSAL: if that write fails the answer is still 200 and the detail says so; the row is committed.
        var snapshotProblem = snapshot is null ? null : await WebhookSnapshotUpload.StoreAsync(services, aiEvent, snapshot, snapshotType, logger, ct);
        await republisher.TryPublishAsync(aiEvent, ct);
        return Reply(StatusCodes.Status200OK, "stored", snapshotProblem);
    }

    private static IResult Reply(int status, string result, string? detail) =>
        Results.Json(new { status = result, detail }, statusCode: status);
}
