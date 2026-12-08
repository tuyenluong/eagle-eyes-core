namespace EagleEyes.Contracts;

/// <summary>
/// One reason one field of an incoming event is unacceptable. The field name is the wire name from
/// the Integration Contract (<c>camera_id</c>, <c>module_id_version</c>, ...), not the C# property
/// name, so an operator can match the message against the payload they are looking at.
/// </summary>
/// <param name="Field">Wire name of the offending field.</param>
/// <param name="Reason">What is wrong with it, in words an operator can act on.</param>
public sealed record AiEventValidationError(string Field, string Reason)
{
    /// <inheritdoc />
    public override string ToString() => $"{Field}: {Reason}";
}

/// <summary>
/// The outcome of validating one incoming event. Events come from a bought AI provider over MQTT,
/// so they are untrusted input: every reason to reject is collected rather than the first one,
/// because a provider integration is debugged from one log line at a time.
/// </summary>
public sealed class AiEventValidationResult
{
    private static readonly AiEventValidationResult ValidResult = new([]);

    private AiEventValidationResult(IReadOnlyList<AiEventValidationError> errors) => Errors = errors;

    /// <summary>Every reason the event was rejected. Empty when the event is acceptable.</summary>
    public IReadOnlyList<AiEventValidationError> Errors { get; }

    /// <summary>True when the event carries no problems at all.</summary>
    public bool IsValid => Errors.Count == 0;

    /// <summary>The single shared result for an acceptable event.</summary>
    /// <returns>A valid result with no errors.</returns>
    public static AiEventValidationResult Valid() => ValidResult;

    /// <summary>Builds a failed result from a non-empty list of errors.</summary>
    /// <param name="errors">The reasons the event was rejected.</param>
    /// <returns>A result that is not valid.</returns>
    /// <exception cref="ArgumentException"><paramref name="errors"/> is empty.</exception>
    public static AiEventValidationResult Invalid(IReadOnlyList<AiEventValidationError> errors)
    {
        ArgumentNullException.ThrowIfNull(errors);
        if (errors.Count == 0)
        {
            throw new ArgumentException("An invalid result needs at least one error.", nameof(errors));
        }

        return new AiEventValidationResult(errors);
    }

    /// <summary>All the reasons, one per line, for a log entry or an exception message.</summary>
    /// <returns>A human-readable list of the problems, or a note that there were none.</returns>
    public override string ToString() =>
        IsValid ? "valid" : string.Join(Environment.NewLine, Errors.Select(e => e.ToString()));
}

/// <summary>
/// Thrown when an event that must be usable is not. Carries every field-level reason, so the
/// message that reaches the operator says which field and why.
/// </summary>
public sealed class AiEventValidationException : Exception
{
    /// <summary>Creates the exception from a failed validation result.</summary>
    /// <param name="result">The result that failed.</param>
    /// <exception cref="ArgumentException">The result is valid.</exception>
    public AiEventValidationException(AiEventValidationResult result)
        : base(BuildMessage(result))
    {
        Errors = result.Errors;
    }

    /// <summary>Creates the exception from a single field-level reason.</summary>
    /// <param name="error">The reason.</param>
    public AiEventValidationException(AiEventValidationError error)
        : this(AiEventValidationResult.Invalid([error ?? throw new ArgumentNullException(nameof(error))]))
    {
    }

    /// <summary>Every field-level reason the event was rejected.</summary>
    public IReadOnlyList<AiEventValidationError> Errors { get; }

    private static string BuildMessage(AiEventValidationResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.IsValid)
        {
            throw new ArgumentException("A valid result is not an error.", nameof(result));
        }

        return $"The event was rejected ({result.Errors.Count} problem(s)):{Environment.NewLine}{result}";
    }
}
