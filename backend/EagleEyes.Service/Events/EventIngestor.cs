using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace EagleEyes.Service.Events;

/// <summary>
/// Screens one event and stores it. The whole of what happens to an event once it is off the bus,
/// kept separate from the transport so it can be driven without a broker.
/// </summary>
/// <remarks>
/// <para>
/// Two things the validator cannot judge, because it has no clock and no state, are decided here.
/// </para>
/// <para>
/// <b>Out of order.</b> Accepted and stored. The frame time is in the event, the table is indexed
/// on <c>(camera_id, ts_utc)</c>, and the overlay is placed by frame time rather than arrival time
/// (D16). Arrival order carries no meaning on an at-least-once bus, so ordering is a read-side
/// concern. An event that arrives late is still a detection that happened.
/// </para>
/// <para>
/// <b>Same id, different content.</b> The first row wins and the later copy is dropped, counted as
/// a conflict and logged with the fields that differ. The <c>event_id</c> IS the identity of the
/// detection (D6), so two different stories under one id is a producer fault; overwriting would let
/// a late, wrong copy silently replace a right one, and storing both would break the dedupe key
/// every consumer relies on. Loud and countable, not quiet.
/// </para>
/// </remarks>
public sealed class EventIngestor(EventStore store, EventCounters counters, ILogger<EventIngestor> logger)
{
    /// <summary>The counters this ingestor is filling in.</summary>
    public EventCounters Counters => counters;

    /// <summary>Validates and stores one event that the adapter has already read off the wire.</summary>
    /// <param name="aiEvent">The event, as received and untrusted.</param>
    /// <param name="cancellationToken">Stops the write.</param>
    /// <returns>What happened to it.</returns>
    public async Task<EventOutcome> IngestAsync(AiEvent? aiEvent, CancellationToken cancellationToken)
    {
        var validation = AiEventValidator.Validate(aiEvent);
        if (!validation.IsValid)
        {
            counters.Record(EventOutcome.Rejected);
            logger.LogWarning(
                "Rejected an event from the AI bus ({ProblemCount} problem(s)): {Problems}. event_id as received: '{EventId}', camera: '{CameraId}', module: '{Module}'. Rejected total: {RejectedTotal}.",
                validation.Errors.Count,
                validation.ToString(),
                aiEvent?.EventId ?? "<none>",
                aiEvent?.CameraId ?? "<none>",
                aiEvent?.ModuleIdVersion ?? "<none>",
                counters.Count(EventOutcome.Rejected));
            return EventOutcome.Rejected;
        }

        StoreResult result;
        try
        {
            result = await store.StoreAsync(aiEvent!, DateTimeOffset.UtcNow, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A consumer that dies on one bad event is worse than one that loses it, so nothing
            // thrown by a single event is allowed past here.
            counters.Record(EventOutcome.StoreFailed);
            logger.LogError(
                ex,
                "Storing event '{EventId}' from camera '{CameraId}' threw. Store failures total: {StoreFailedTotal}.",
                aiEvent!.EventId,
                aiEvent.CameraId,
                counters.Count(EventOutcome.StoreFailed));
            return EventOutcome.StoreFailed;
        }

        counters.Record(result.Outcome);
        switch (result.Outcome)
        {
            case EventOutcome.Stored:
                logger.LogDebug("Stored event '{EventId}' from camera '{CameraId}'.", aiEvent!.EventId, aiEvent.CameraId);
                break;
            case EventOutcome.DuplicateIgnored:
                break;
            case EventOutcome.DuplicateConflict:
                logger.LogWarning(
                    "Dropped a second event carrying event_id '{EventId}' (camera '{CameraId}'): {Detail} Conflicts total: {ConflictTotal}.",
                    aiEvent!.EventId,
                    aiEvent.CameraId,
                    result.Detail,
                    counters.Count(EventOutcome.DuplicateConflict));
                break;
            default:
                logger.LogError(
                    "Could not store event '{EventId}' from camera '{CameraId}': {Detail} Not-stored total: {NotStored}.",
                    aiEvent!.EventId,
                    aiEvent.CameraId,
                    result.Detail,
                    counters.NotStored);
                break;
        }

        return result.Outcome;
    }
}
