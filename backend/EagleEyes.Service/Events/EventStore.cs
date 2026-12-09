using EagleEyes.Contracts.V1;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EagleEyes.Service.Events;

/// <summary>The result of one attempt to store one event, and what we found out while trying.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Detail">What to tell the log. Empty when the event simply stored.</param>
/// <param name="Cursor">
/// The stream cursor the row was given (its <c>id</c>: SQLite AUTOINCREMENT, so it only goes up and
/// is never reused). Set only when <paramref name="Outcome"/> is <see cref="EventOutcome.Stored"/>.
/// </param>
public readonly record struct StoreResult(EventOutcome Outcome, string Detail, long Cursor = 0);

/// <summary>
/// Stores an accepted event exactly once. Idempotency is the database's guarantee, not ours: we
/// insert, and we let the unique index <c>ux_events_event_id</c> refuse the second copy (D6).
/// </summary>
/// <remarks>
/// <para>
/// There is deliberately no "does this id exist?" query before the insert. Two deliveries racing
/// each other both pass such a check and both insert, which is exactly the bug the unique index
/// exists to make impossible. The only read of the existing row happens AFTER a refused insert, to
/// decide whether the duplicate was a harmless replay or a contradiction worth shouting about.
/// </para>
/// <para>
/// Every connection is opened through <see cref="EagleEyesDb.Options"/>, which is what puts the
/// busy timeout and WAL on the connection. Nothing here opens a connection any other way.
/// </para>
/// </remarks>
public sealed class EventStore(DbContextOptions<EagleEyesDbContext> options, ILogger<EventStore> logger)
{
    // SQLite's own words for the two refusals we can tell apart and must not confuse.
    private const string UniqueViolation = "UNIQUE constraint failed";
    private const string ForeignKeyViolation = "FOREIGN KEY constraint failed";
    private const string CheckViolation = "CHECK constraint failed";

    /// <summary>
    /// Inserts one event, or reports why not. Call only with an event the validator has accepted.
    /// </summary>
    /// <param name="aiEvent">The accepted event.</param>
    /// <param name="receivedAt">Arrival time, stored for the record and never used to place an overlay (D16).</param>
    /// <param name="cancellationToken">Stops the write.</param>
    /// <returns>What happened, with the detail the log needs.</returns>
    public async Task<StoreResult> StoreAsync(AiEvent aiEvent, DateTimeOffset receivedAt, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aiEvent);
        var row = EventRowMapper.ToRow(aiEvent, receivedAt);

        await using var db = new EagleEyesDbContext(options);
        db.Events.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return new StoreResult(EventOutcome.Stored, "", row.Id);
        }
        catch (DbUpdateException ex) when (Says(ex, UniqueViolation))
        {
            // The index did the work. Now, and only now, look at what is already stored.
            return await ClassifyDuplicateAsync(aiEvent, row, cancellationToken);
        }
        catch (DbUpdateException ex) when (Says(ex, ForeignKeyViolation))
        {
            return new StoreResult(
                EventOutcome.StoreRefused,
                $"the database has no camera '{row.CameraId}', so the event cannot be attached to one. " +
                "The AI server is not the source of truth for cameras (D7): add the camera, or fix the id the provider sends.");
        }
        catch (DbUpdateException ex) when (Says(ex, CheckViolation))
        {
            return new StoreResult(
                EventOutcome.StoreRefused,
                $"a database check constraint refused the row: {Innermost(ex).Message}");
        }
        catch (DbUpdateException ex)
        {
            return new StoreResult(
                EventOutcome.StoreFailed,
                $"the write failed and may succeed on a retry: {Innermost(ex).GetType().Name}: {Innermost(ex).Message}");
        }
    }

    /// <summary>
    /// Reads stored events with a cursor greater than <paramref name="afterCursor"/>, in cursor order.
    /// This is the catch-up read of the event stream (see "Event stream catch-up" in Protos/README.md).
    /// </summary>
    /// <param name="afterCursor">Exclusive lower bound.</param>
    /// <param name="max">Page size.</param>
    /// <param name="cancellationToken">Stops the read.</param>
    /// <returns>Up to <paramref name="max"/> events, oldest cursor first.</returns>
    public async Task<IReadOnlyList<StreamedEvent>> ReadAfterAsync(long afterCursor, int max, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var rows = await db.Events.AsNoTracking()
            .Where(e => e.Id > afterCursor)
            .OrderBy(e => e.Id)
            .Take(max)
            .ToListAsync(cancellationToken);
        return rows.Select(r => new StreamedEvent { Cursor = (ulong)r.Id, Event = EventRowMapper.ToAiEvent(r) }).ToList();
    }

    private async Task<StoreResult> ClassifyDuplicateAsync(AiEvent aiEvent, Data.Event row, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var stored = await db.Events.AsNoTracking()
            .FirstOrDefaultAsync(e => e.EventId == row.EventId, cancellationToken);

        if (stored is null)
        {
            // The unique index refused it but the row is not there: the only other unique index on
            // the table belongs to another entity, so this is worth saying out loud rather than
            // filing as a duplicate.
            return new StoreResult(
                EventOutcome.StoreFailed,
                $"a unique constraint refused event_id '{row.EventId}' but no stored row has that id. " +
                "Something other than the dedupe index refused the insert.");
        }

        var differences = EventRowMapper.Differences(stored, row);
        if (differences.Count == 0)
        {
            logger.LogDebug(
                "Event {EventId} is a replay of a row we already hold; ignored, which is what at-least-once delivery means.",
                row.EventId);
            return new StoreResult(EventOutcome.DuplicateIgnored, "");
        }

        return new StoreResult(
            EventOutcome.DuplicateConflict,
            $"the stored row with the same id says something different, in: {string.Join("; ", differences)}. " +
            "The first row is kept and this copy is dropped: the id is the identity of the detection, " +
            $"so two different contents under one id is a producer fault. Provider module: {aiEvent.ModuleIdVersion}.");
    }

    private static bool Says(Exception ex, string what) =>
        Innermost(ex).Message.Contains(what, StringComparison.OrdinalIgnoreCase);

    private static Exception Innermost(Exception ex)
    {
        var e = ex;
        while (e.InnerException is not null)
        {
            e = e.InnerException;
        }

        return e;
    }
}
