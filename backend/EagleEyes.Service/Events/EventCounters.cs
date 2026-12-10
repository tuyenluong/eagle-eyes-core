using System.Collections.Concurrent;

namespace EagleEyes.Service.Events;

/// <summary>What happened to one delivered message.</summary>
public enum EventOutcome
{
    /// <summary>Stored. One new row.</summary>
    Stored,

    /// <summary>The payload could not be read at all: not our encoding, or truncated.</summary>
    Unparseable,

    /// <summary>Read, but refused by the validator. The field-level reasons are logged.</summary>
    Rejected,

    /// <summary>A replay of an <c>event_id</c> we already hold, byte for byte the same story. Ignored.</summary>
    DuplicateIgnored,

    /// <summary>Same <c>event_id</c>, different content. The first row is kept and this copy is dropped loudly.</summary>
    DuplicateConflict,

    /// <summary>Valid, but the database refused it: an unknown <c>camera_id</c>, or a check constraint.</summary>
    StoreRefused,

    /// <summary>The database was unavailable or errored in a way a retry might fix.</summary>
    StoreFailed,
}

/// <summary>
/// Counts every delivered message by outcome, so that nothing is discarded silently: "An
/// integration that fails quietly is the failure mode we said we would not accept."
/// </summary>
/// <remarks>
/// Deliberately a plain in-process counter set rather than a Prometheus client: the scrape endpoint
/// (seam S15) is a separate card, and this is the shape it will read from. Readable by a human at
/// <c>/health/events</c> and written to the log on an interval.
/// </remarks>
public sealed class EventCounters
{
    private readonly ConcurrentDictionary<EventOutcome, long> _counts = new();
    private long _received;
    private long _unauthenticated;
    private long _insecureRefused;

    /// <summary>Messages taken off the bus, whatever became of them.</summary>
    public long Received => Interlocked.Read(ref _received);

    /// <summary>Webhook requests refused for a missing or wrong credential (PROPOSAL scheme, see WebhookAuth).</summary>
    public long Unauthenticated => Interlocked.Read(ref _unauthenticated);

    /// <summary>Webhook requests refused because they were not HTTPS (or no server is configured).</summary>
    public long InsecureRefused => Interlocked.Read(ref _insecureRefused);

    /// <summary>Counts one unauthenticated webhook request.</summary>
    public void RecordUnauthenticated() => Interlocked.Increment(ref _unauthenticated);

    /// <summary>Counts one webhook request refused for transport.</summary>
    public void RecordInsecureRefused() => Interlocked.Increment(ref _insecureRefused);

    /// <summary>Counts one delivery before anything has been decided about it.</summary>
    public void Delivered() => Interlocked.Increment(ref _received);

    /// <summary>Counts one outcome.</summary>
    /// <param name="outcome">What happened to the message.</param>
    public void Record(EventOutcome outcome) =>
        _counts.AddOrUpdate(outcome, 1, static (_, v) => v + 1);

    /// <summary>Reads one counter.</summary>
    /// <param name="outcome">The outcome to read.</param>
    /// <returns>How many messages had that outcome.</returns>
    public long Count(EventOutcome outcome) => _counts.TryGetValue(outcome, out var v) ? v : 0;

    /// <summary>Everything that was not stored. The number an operator actually cares about.</summary>
    public long NotStored =>
        Count(EventOutcome.Unparseable) + Count(EventOutcome.Rejected) +
        Count(EventOutcome.DuplicateIgnored) + Count(EventOutcome.DuplicateConflict) +
        Count(EventOutcome.StoreRefused) + Count(EventOutcome.StoreFailed);

    /// <summary>A snapshot an endpoint can serialise.</summary>
    /// <returns>Received, plus one entry per outcome.</returns>
    public IReadOnlyDictionary<string, long> Snapshot()
    {
        var d = new Dictionary<string, long>(StringComparer.Ordinal) { ["received"] = Received };
        foreach (var outcome in Enum.GetValues<EventOutcome>())
        {
            d[Name(outcome)] = Count(outcome);
        }

        d["not_stored"] = NotStored;
        d["webhook_unauthenticated"] = Unauthenticated;
        d["webhook_insecure_refused"] = InsecureRefused;
        return d;
    }

    /// <summary>One log line holding every counter.</summary>
    /// <returns>The counters, as <c>name=value</c> pairs.</returns>
    public override string ToString() =>
        string.Join(" ", Snapshot().Select(kv => $"{kv.Key}={kv.Value}"));

    private static string Name(EventOutcome outcome) => outcome switch
    {
        EventOutcome.Stored => "stored",
        EventOutcome.Unparseable => "unparseable",
        EventOutcome.Rejected => "rejected_invalid",
        EventOutcome.DuplicateIgnored => "duplicate_ignored",
        EventOutcome.DuplicateConflict => "duplicate_conflict",
        EventOutcome.StoreRefused => "store_refused",
        EventOutcome.StoreFailed => "store_failed",
        _ => outcome.ToString().ToLowerInvariant(),
    };
}
