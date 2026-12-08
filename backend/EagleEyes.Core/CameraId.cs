namespace EagleEyes.Core;

/// <summary>
/// Validated identifier of a camera. Ids are trimmed and compared case-insensitively.
/// </summary>
public readonly record struct CameraId
{
    /// <summary>Creates a camera id from a non-empty string.</summary>
    /// <exception cref="ArgumentException">The value is null, empty or whitespace.</exception>
    public CameraId(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        Value = value.Trim().ToLowerInvariant();
    }

    /// <summary>The normalised id (trimmed, lower case).</summary>
    public string Value { get; }

    /// <inheritdoc />
    public override string ToString() => Value;
}
