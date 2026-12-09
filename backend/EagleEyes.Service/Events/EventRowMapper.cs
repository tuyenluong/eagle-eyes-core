using EagleEyes.Contracts.V1;
using EagleEyes.Data;

namespace EagleEyes.Service.Events;

/// <summary>
/// Turns an accepted <see cref="AiEvent"/> into the database row. Both sides of this mapping are
/// ours: the generated contract type and our own schema. No provider vocabulary is involved.
/// </summary>
internal static class EventRowMapper
{
    /// <summary>Builds the row to insert.</summary>
    /// <param name="aiEvent">An event the validator has accepted.</param>
    /// <param name="receivedAt">Arrival time.</param>
    /// <returns>The row.</returns>
    public static Data.Event ToRow(AiEvent aiEvent, DateTimeOffset receivedAt) => new()
    {
        EventId = aiEvent.EventId,
        CameraId = aiEvent.CameraId,
        // An absent optional field is a recorded gap, stored as NULL, never defaulted to something
        // that reads like data (provider requirement 8).
        RuleId = Null(aiEvent.RuleId),
        ModuleIdVersion = aiEvent.ModuleIdVersion,
        EventClass = aiEvent.Class,
        ZoneId = Null(aiEvent.ZoneId),
        // The column holds whole microseconds, so the mapped row carries what the database will hold;
        // Differences compares it against a stored row.
        TsUtc = EagleEyesDbContext.ToStoredPrecision(aiEvent.TsUtc.ToDateTimeOffset()),
        // The column is whole microseconds from the start of the stream; the wire carries a duration.
        Pts = aiEvent.Pts is null ? null : aiEvent.Pts.ToTimeSpan().Ticks / 10,
        Confidence = aiEvent.Confidence,
        BboxLeft = aiEvent.Bbox?.Left,
        BboxTop = aiEvent.Bbox?.Top,
        BboxRight = aiEvent.Bbox?.Right,
        BboxBottom = aiEvent.Bbox?.Bottom,
        ClipRef = Null(aiEvent.ClipRef),
        SchemaVersion = aiEvent.SchemaVersion,
        ReceivedAt = EagleEyesDbContext.ToStoredPrecision(receivedAt),
    };

    /// <summary>Rebuilds the wire event from a stored row, for the event stream's catch-up read.</summary>
    /// <param name="row">The stored row.</param>
    /// <returns>The event. A NULL column comes back as the field's empty value, which is how it arrived.</returns>
    public static AiEvent ToAiEvent(Data.Event row) => new()
    {
        SchemaVersion = row.SchemaVersion,
        EventId = row.EventId,
        CameraId = row.CameraId,
        RuleId = row.RuleId ?? "",
        ModuleIdVersion = row.ModuleIdVersion,
        Class = row.EventClass,
        ZoneId = row.ZoneId ?? "",
        TsUtc = Google.Protobuf.WellKnownTypes.Timestamp.FromDateTimeOffset(row.TsUtc),
        Pts = row.Pts is null ? null : Google.Protobuf.WellKnownTypes.Duration.FromTimeSpan(TimeSpan.FromTicks(row.Pts.Value * 10)),
        Confidence = row.Confidence,
        Bbox = row.BboxLeft is null
            ? null
            : new BoundingBox { Left = row.BboxLeft.Value, Top = row.BboxTop!.Value, Right = row.BboxRight!.Value, Bottom = row.BboxBottom!.Value },
        ClipRef = row.ClipRef ?? "",
    };

    /// <summary>
    /// What a stored row and a freshly arrived copy of the same <c>event_id</c> disagree about.
    /// Arrival time is not compared: a replay arrives later by definition.
    /// </summary>
    /// <param name="stored">The row already in the database.</param>
    /// <param name="arrived">The row we tried to insert.</param>
    /// <returns>One entry per differing field, naming both values.</returns>
    public static IReadOnlyList<string> Differences(Data.Event stored, Data.Event arrived)
    {
        var d = new List<string>();
        Compare(d, "camera", stored.CameraId, arrived.CameraId);
        Compare(d, "rule", stored.RuleId, arrived.RuleId);
        Compare(d, "module", stored.ModuleIdVersion, arrived.ModuleIdVersion);
        Compare(d, "class", stored.EventClass, arrived.EventClass);
        Compare(d, "zone", stored.ZoneId, arrived.ZoneId);
        Compare(d, "frame time", stored.TsUtc, arrived.TsUtc);
        Compare(d, "stream offset", stored.Pts, arrived.Pts);
        Compare(d, "confidence", stored.Confidence, arrived.Confidence);
        Compare(d, "box left", stored.BboxLeft, arrived.BboxLeft);
        Compare(d, "box top", stored.BboxTop, arrived.BboxTop);
        Compare(d, "box right", stored.BboxRight, arrived.BboxRight);
        Compare(d, "box bottom", stored.BboxBottom, arrived.BboxBottom);
        Compare(d, "clip", stored.ClipRef, arrived.ClipRef);
        Compare(d, "schema version", stored.SchemaVersion, arrived.SchemaVersion);
        return d;
    }

    private static void Compare<T>(List<string> into, string what, T a, T b)
    {
        if (!EqualityComparer<T>.Default.Equals(a, b))
        {
            into.Add($"{what} (stored '{a}', arrived '{b}')");
        }
    }

    private static string? Null(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}
