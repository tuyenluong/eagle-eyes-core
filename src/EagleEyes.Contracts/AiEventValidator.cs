using EagleEyes.Contracts.V1;

namespace EagleEyes.Contracts;

/// <summary>
/// Screens an incoming event against the Integration Contract. The AI side is bought, not built, so
/// an event is untrusted input from a third party: every rejection names the field and says why, in
/// terms an operator reading an MQTT payload can match up.
/// </summary>
/// <remarks>
/// <para>
/// Required: <c>schema_version</c>, <c>event_id</c>, <c>camera_id</c>, <c>module_id_version</c>,
/// <c>class</c>, <c>ts_utc</c>, <c>confidence</c>.
/// </para>
/// <para>
/// Allowed to be absent, because the documents say so: <c>rule_id</c> and <c>zone_id</c> (rules may
/// be evaluated on our side, and a detection can fall outside every zone), <c>pts</c> (an open
/// question in the note), <c>bbox</c> (not every event is a box), and <c>clip_ref</c> (seam S6: a
/// failed clip write leaves "the event still exists with an empty <c>clip_ref</c>"). An absent
/// optional field is a recorded gap, which is what provider requirement 8 asks for: "anything they
/// cannot supply is recorded as a gap, not quietly defaulted".
/// </para>
/// <para>
/// What this does NOT check: whether the <c>camera_id</c>, <c>rule_id</c> or <c>zone_id</c> exist in
/// our configuration, and whether <c>ts_utc</c> is plausible against the local clock. Both need
/// state this project does not have, and both belong to the component that stores events.
/// </para>
/// </remarks>
public static class AiEventValidator
{
    // 1970-01-01T00:00:01Z. A protobuf Timestamp of 0 is what an absent instant reads as, and no
    // CCTV frame predates the epoch, so 0 or negative means "not set" rather than "very old".
    private const long MinTsUtcSeconds = 1;

    // 9999-12-31T23:59:59Z, the top of the range a .NET DateTimeOffset can hold.
    private const long MaxTsUtcSeconds = 253402300799;

    private const int MaxNanos = 999_999_999;

    /// <summary>Collects every reason the event is unacceptable.</summary>
    /// <param name="aiEvent">The event as received.</param>
    /// <returns>A valid result, or one carrying one error per offending field.</returns>
    public static AiEventValidationResult Validate(AiEvent? aiEvent)
    {
        if (aiEvent is null)
        {
            return AiEventValidationResult.Invalid(
                [new AiEventValidationError("event", "the payload was empty; nothing could be read from it.")]);
        }

        var errors = new List<AiEventValidationError>();

        var versionError = EventSchema.Check(aiEvent.SchemaVersion);
        if (versionError is not null)
        {
            errors.Add(versionError);
        }

        RequireText(errors, "event_id", aiEvent.EventId, "the deduplication key; delivery is at-least-once, so an event without it cannot be made idempotent");
        RequireText(errors, "camera_id", aiEvent.CameraId, "which camera the detection came from");
        RequireText(errors, "class", aiEvent.Class, "what was detected, for example \"person\"");

        if (ModuleVersion.TryParse(aiEvent.ModuleIdVersion, "module_id_version", out _, out var moduleError) is false)
        {
            errors.Add(moduleError!);
        }

        ValidateTsUtc(errors, aiEvent);
        ValidatePts(errors, aiEvent);
        ValidateConfidence(errors, aiEvent.Confidence);
        ValidateBbox(errors, aiEvent.Bbox);

        return errors.Count == 0 ? AiEventValidationResult.Valid() : AiEventValidationResult.Invalid(errors);
    }

    /// <summary>Throws unless the event is acceptable.</summary>
    /// <param name="aiEvent">The event as received.</param>
    /// <exception cref="AiEventValidationException">The event is unacceptable; the message names every field.</exception>
    public static void ThrowIfInvalid(AiEvent? aiEvent)
    {
        var result = Validate(aiEvent);
        if (!result.IsValid)
        {
            throw new AiEventValidationException(result);
        }
    }

    private static void RequireText(
        List<AiEventValidationError> errors,
        string field,
        string? value,
        string whatItIsFor)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            errors.Add(new AiEventValidationError(field, $"required, and missing. It is {whatItIsFor}."));
        }
    }

    private static void ValidateTsUtc(List<AiEventValidationError> errors, AiEvent aiEvent)
    {
        if (aiEvent.TsUtc is null)
        {
            errors.Add(new AiEventValidationError(
                "ts_utc",
                "required, and missing. It is the frame time the overlay is placed by; arrival time is not a substitute."));
            return;
        }

        var ts = aiEvent.TsUtc;
        if (ts.Seconds < MinTsUtcSeconds || ts.Seconds > MaxTsUtcSeconds)
        {
            errors.Add(new AiEventValidationError(
                "ts_utc",
                $"{ts.Seconds} seconds from the epoch is not a frame time. Expected an instant between 1970-01-01T00:00:01Z and 9999-12-31T23:59:59Z; a value of 0 is what an absent timestamp reads as."));
        }

        if (ts.Nanos is < 0 or > MaxNanos)
        {
            errors.Add(new AiEventValidationError(
                "ts_utc",
                $"the fractional part is {ts.Nanos} nanoseconds, which is outside 0 to {MaxNanos}."));
        }
    }

    private static void ValidatePts(List<AiEventValidationError> errors, AiEvent aiEvent)
    {
        // Absent is allowed: the note's open question "Whether we accept a provider that cannot
        // supply `pts`" is undecided, so a gap is recorded rather than invented.
        if (aiEvent.Pts is null)
        {
            return;
        }

        var pts = aiEvent.Pts;
        if (pts.Seconds < 0 || pts.Nanos < 0)
        {
            errors.Add(new AiEventValidationError(
                "pts",
                $"{pts.Seconds}s {pts.Nanos}ns is negative. It is an offset from the start of the stream, so it cannot run backwards."));
        }
        else if (pts.Nanos > MaxNanos)
        {
            errors.Add(new AiEventValidationError(
                "pts",
                $"the fractional part is {pts.Nanos} nanoseconds, which is outside 0 to {MaxNanos}."));
        }
    }

    private static void ValidateConfidence(List<AiEventValidationError> errors, double confidence)
    {
        if (double.IsNaN(confidence))
        {
            errors.Add(new AiEventValidationError("confidence", "is not a number. Expected a value between 0 and 1 inclusive."));
            return;
        }

        if (confidence is < 0.0 or > 1.0)
        {
            errors.Add(new AiEventValidationError(
                "confidence",
                $"{confidence.ToString("R", System.Globalization.CultureInfo.InvariantCulture)} is outside 0 to 1 inclusive. A percentage or a 0 to 100 score has to be scaled at the adapter."));
        }
    }

    private static void ValidateBbox(List<AiEventValidationError> errors, BoundingBox? bbox)
    {
        // Absent is allowed: not every event is a detection box, and provider requirement 8 says a
        // field they cannot supply is recorded as a gap rather than defaulted to a full-frame box.
        if (bbox is null)
        {
            return;
        }

        var edges = new (string Name, double Value)[]
        {
            ("bbox.left", bbox.Left),
            ("bbox.top", bbox.Top),
            ("bbox.right", bbox.Right),
            ("bbox.bottom", bbox.Bottom),
        };

        var anyEdgeBad = false;
        foreach (var (name, value) in edges)
        {
            if (!NormalizedGeometry.IsNormalized(value))
            {
                anyEdgeBad = true;
                errors.Add(new AiEventValidationError(
                    name,
                    $"{value.ToString("R", System.Globalization.CultureInfo.InvariantCulture)} is outside the normalised 0 to 1 space the contract is written in. Pixel or 0 to 8192 coordinates have to be converted at the adapter."));
            }
        }

        if (anyEdgeBad)
        {
            return;
        }

        if (bbox.Left > bbox.Right)
        {
            errors.Add(new AiEventValidationError("bbox", $"left ({bbox.Left}) is to the right of right ({bbox.Right}); the box is inside out."));
        }

        if (bbox.Top > bbox.Bottom)
        {
            errors.Add(new AiEventValidationError("bbox", $"top ({bbox.Top}) is below bottom ({bbox.Bottom}); the box is inside out."));
        }
    }
}
