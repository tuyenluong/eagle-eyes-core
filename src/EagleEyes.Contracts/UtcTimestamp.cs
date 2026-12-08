using System.Globalization;
using Google.Protobuf.WellKnownTypes;

namespace EagleEyes.Contracts;

/// <summary>
/// The one place a <c>ts_utc</c> that arrived as text is turned into an instant. The adapter at the
/// AI boundary needs it: a provider publishes JSON, and a timestamp written without a timezone is
/// the classic way an overlay ends up hours out of place (D16, "<c>ts_utc</c> and <c>pts</c> place
/// the overlay by frame time, not arrival time").
/// </summary>
/// <remarks>
/// A string with no offset is REJECTED rather than assumed to be UTC or local. The AI server, the
/// VMS PC and the cameras are separate machines kept together only by NTP, so guessing a timezone
/// here would silently move every box on the screen.
/// </remarks>
public static class UtcTimestamp
{
    /// <summary>
    /// Parses an ISO-8601 instant that carries an explicit timezone, reporting why it failed instead
    /// of throwing.
    /// </summary>
    /// <param name="value">The raw text, for example <c>2026-12-08T04:05:06.123Z</c>.</param>
    /// <param name="fieldName">Wire name to report the failure against.</param>
    /// <param name="timestamp">The parsed instant in UTC, or null when parsing failed.</param>
    /// <param name="error">Why it failed, or null on success.</param>
    /// <returns>True when the text parsed.</returns>
    public static bool TryParse(
        string? value,
        string fieldName,
        out Timestamp? timestamp,
        out AiEventValidationError? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        timestamp = null;
        error = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = new AiEventValidationError(
                fieldName,
                "required, and missing. Expected an ISO-8601 instant in UTC, for example \"2026-12-08T04:05:06.123Z\".");
            return false;
        }

        // RoundtripKind is what distinguishes the three cases: a trailing 'Z' gives Utc, an explicit
        // offset gives Local, and no timezone at all gives Unspecified. Only the last is a reject.
        if (!DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            error = new AiEventValidationError(
                fieldName,
                $"\"{value}\" is not an ISO-8601 timestamp. Expected something like \"2026-12-08T04:05:06.123Z\".");
            return false;
        }

        if (parsed.Kind == DateTimeKind.Unspecified)
        {
            error = new AiEventValidationError(
                fieldName,
                $"\"{value}\" has no timezone, so the instant it means is unknown. Expected a trailing \"Z\" or an explicit offset such as \"+07:00\"; the frame time is never assumed to be local.");
            return false;
        }

        var instant = DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        timestamp = Timestamp.FromDateTimeOffset(instant.ToUniversalTime());
        return true;
    }

    /// <summary>Parses an ISO-8601 instant that carries an explicit timezone, or throws.</summary>
    /// <param name="value">The raw text.</param>
    /// <param name="fieldName">Wire name to report the failure against.</param>
    /// <returns>The parsed instant in UTC.</returns>
    /// <exception cref="AiEventValidationException">The text is missing, unparseable or has no timezone.</exception>
    public static Timestamp Parse(string? value, string fieldName = "ts_utc")
    {
        if (!TryParse(value, fieldName, out var timestamp, out var error))
        {
            throw new AiEventValidationException(error!);
        }

        return timestamp!;
    }
}
