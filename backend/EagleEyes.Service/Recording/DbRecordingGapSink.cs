using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace EagleEyes.Service.Recording;

/// <summary>
/// Stores each outage the supervisor reports as one row in <c>recording_gaps</c>, so the timeline
/// can draw it.
/// </summary>
/// <remarks>
/// <para>
/// Every write opens its own short-lived context through the options it was given, which is what
/// puts the busy timeout and WAL on the connection. A database refusal (unknown camera, a check
/// constraint) propagates: the supervisor logs a failed gap write and keeps recording.
/// </para>
/// <para>
/// <c>detail</c> is TEXT with no length limit, but it usually carries the last stderr line of the
/// recording process, and a misbehaving process can write a single line of any size. It is cut to
/// <see cref="MaxDetailLength"/> characters so one bad line cannot bloat the table; the cause of a
/// gap is always in the first few hundred characters.
/// </para>
/// </remarks>
public sealed class DbRecordingGapSink(DbContextOptions<EagleEyesDbContext> options, ILogger<DbRecordingGapSink> logger)
    : IRecordingGapSink
{
    /// <summary>The longest <c>detail</c> stored; anything longer is truncated.</summary>
    public const int MaxDetailLength = 1000;

    /// <inheritdoc />
    /// <exception cref="ArgumentException">
    /// <paramref name="end"/> is not after <paramref name="start"/> at the precision the column
    /// stores (whole microseconds), so the row would break <c>ck_recording_gaps_ended_after_started</c>.
    /// </exception>
    public async Task RecordAsync(
        CameraId camera,
        DateTimeOffset start,
        DateTimeOffset end,
        GapReason reason,
        string? detail,
        CancellationToken cancellationToken)
    {
        // Compare what will be stored, not what was passed: two instants less than a microsecond
        // apart are distinct in memory but equal in the column, and the CHECK would refuse them.
        var storedStart = EagleEyesDbContext.ToStoredPrecision(start);
        var storedEnd = EagleEyesDbContext.ToStoredPrecision(end);
        if (storedEnd <= storedStart)
        {
            throw new ArgumentException(
                $"A gap must end after it starts; got {storedStart:O} to {storedEnd:O} at the stored precision.",
                nameof(end));
        }

        var row = new Data.RecordingGap
        {
            CameraId = camera.Value,
            StartedAt = storedStart,
            EndedAt = storedEnd,
            Reason = reason,
            Detail = Truncate(detail),
        };

        await using var db = new EagleEyesDbContext(options);
        db.RecordingGaps.Add(row);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        logger.LogDebug(
            "Recorded a {Reason} gap for camera {Camera} from {Start:O} to {End:O}",
            reason, camera, storedStart, storedEnd);
    }

    private static string? Truncate(string? detail)
    {
        if (detail is null || detail.Length <= MaxDetailLength)
        {
            return detail;
        }

        // Never split a surrogate pair: half a character is not valid text.
        var length = char.IsHighSurrogate(detail[MaxDetailLength - 1]) ? MaxDetailLength - 1 : MaxDetailLength;
        return detail[..length];
    }
}
