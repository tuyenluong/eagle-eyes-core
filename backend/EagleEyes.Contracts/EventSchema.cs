using System.Collections.Frozen;

namespace EagleEyes.Contracts;

/// <summary>
/// The version of the payload shapes defined in <c>vms.proto</c>, and the gate that refuses a
/// version this build does not understand.
/// </summary>
/// <remarks>
/// <para>
/// The Integration Contract's design decision is "Every seam carries a version", and for events it
/// names <c>module_id@version</c>. That version identifies the PRODUCER, not the payload shape, which
/// is why the same note leaves open "How an event schema gains a field without breaking consumers,
/// given <c>module_id@version</c> is already carried". So the event carries both: the module version
/// for traceability, and <see cref="CurrentVersion"/> for the shape.
/// </para>
/// <para>
/// A version this build does not know is rejected. An unknown version means a field has been added,
/// removed or re-read somewhere upstream, and the one thing worse than refusing an event is storing
/// a misread one under a <c>event_id</c> that then dedupes the corrected copy away.
/// </para>
/// </remarks>
public static class EventSchema
{
    /// <summary>The payload version this build produces and understands.</summary>
    public const uint CurrentVersion = 1;

    /// <summary>
    /// Every payload version this build can read. It stays a set, not a maximum, because a future
    /// build may well read 1 and 3 but not 2.
    /// </summary>
    public static FrozenSet<uint> SupportedVersions { get; } = new uint[] { CurrentVersion }.ToFrozenSet();

    /// <summary>True when this build can read payloads of that version.</summary>
    /// <param name="version">The version from the payload.</param>
    /// <returns>True when the version is understood.</returns>
    public static bool IsSupported(uint version) => SupportedVersions.Contains(version);

    /// <summary>
    /// The field-level reason an unknown version is unacceptable, phrased for an operator. Null when
    /// the version is fine.
    /// </summary>
    /// <param name="version">The version from the payload.</param>
    /// <param name="fieldName">Wire name to report the failure against.</param>
    /// <returns>The reason, or null when the version is supported.</returns>
    public static AiEventValidationError? Check(uint version, string fieldName = "schema_version")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        if (IsSupported(version))
        {
            return null;
        }

        var supported = string.Join(", ", SupportedVersions.Order());
        var seen = version == 0
            ? "missing (0 is what an absent field reads as)"
            : $"{version}, which this build does not understand";
        return new AiEventValidationError(
            fieldName,
            $"{seen}. This build reads schema version(s) {supported}. The payload is refused rather than read with the wrong field meanings; upgrade the producer or this build.");
    }

    /// <summary>Throws unless this build can read payloads of that version.</summary>
    /// <param name="version">The version from the payload.</param>
    /// <param name="fieldName">Wire name to report the failure against.</param>
    /// <exception cref="UnsupportedSchemaVersionException">The version is not understood.</exception>
    public static void EnsureSupported(uint version, string fieldName = "schema_version")
    {
        var error = Check(version, fieldName);
        if (error is not null)
        {
            throw new UnsupportedSchemaVersionException(version, error);
        }
    }
}

/// <summary>
/// Thrown when a payload declares a schema version this build cannot read. Separate from a plain
/// validation failure because the answer is different: a bad field is a producer bug, an unknown
/// version is a deployment that needs upgrading.
/// </summary>
public sealed class UnsupportedSchemaVersionException : Exception
{
    /// <summary>Creates the exception for a rejected version.</summary>
    /// <param name="version">The version that was refused.</param>
    /// <param name="error">The operator-facing reason.</param>
    public UnsupportedSchemaVersionException(uint version, AiEventValidationError error)
        : base((error ?? throw new ArgumentNullException(nameof(error))).ToString())
    {
        Version = version;
    }

    /// <summary>The version that was refused.</summary>
    public uint Version { get; }
}
