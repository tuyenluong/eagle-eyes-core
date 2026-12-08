namespace EagleEyes.Contracts;

/// <summary>
/// The parsed form of the Integration Contract's <c>module_id@version</c>: which AI module produced
/// an event, and which build of it. Provider requirement 9 is "Model and module versions are visible
/// in every event, so a detection can be traced to a build", and the note's key design decision is
/// "Every seam carries a version ... <c>module_id@version</c> on events".
/// </summary>
/// <remarks>
/// The wire form is one token, exactly as the note writes it, for example
/// <c>person-detector@2.3.1</c>. It is carried in the <c>module_id_version</c> field of the event
/// because a protobuf field name cannot contain '@'; the value keeps the '@'.
/// </remarks>
/// <param name="ModuleId">The module identifier, the part before the '@'.</param>
/// <param name="Version">The build version, the part after the '@'. Not interpreted or compared.</param>
public readonly record struct ModuleVersion(string ModuleId, string Version)
{
    /// <summary>The character that separates the module id from its version.</summary>
    public const char Separator = '@';

    /// <summary>
    /// Parses a <c>module_id@version</c> token, reporting why it failed instead of throwing. This is
    /// the shape to use on the untrusted path, where an event is being screened rather than trusted.
    /// </summary>
    /// <param name="value">The raw token from the event.</param>
    /// <param name="fieldName">Wire name to report the failure against.</param>
    /// <param name="moduleVersion">The parsed value, or default when parsing failed.</param>
    /// <param name="error">Why it failed, or null on success.</param>
    /// <returns>True when the token parsed.</returns>
    public static bool TryParse(
        string? value,
        string fieldName,
        out ModuleVersion moduleVersion,
        out AiEventValidationError? error)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldName);
        moduleVersion = default;
        error = null;

        if (string.IsNullOrWhiteSpace(value))
        {
            error = new AiEventValidationError(
                fieldName,
                $"required, and missing. Expected \"<module_id>{Separator}<version>\", for example \"person-detector{Separator}2.3.1\".");
            return false;
        }

        var parts = value.Split(Separator);
        if (parts.Length != 2)
        {
            var problem = parts.Length == 1
                ? $"has no '{Separator}' separator"
                : $"has {parts.Length - 1} '{Separator}' separators, expected exactly one";
            error = new AiEventValidationError(
                fieldName,
                $"\"{value}\" {problem}. Expected \"<module_id>{Separator}<version>\", for example \"person-detector{Separator}2.3.1\".");
            return false;
        }

        var moduleId = parts[0].Trim();
        var version = parts[1].Trim();
        if (moduleId.Length == 0 || version.Length == 0)
        {
            var side = moduleId.Length == 0 ? "module id" : "version";
            error = new AiEventValidationError(
                fieldName,
                $"\"{value}\" has an empty {side}. Expected \"<module_id>{Separator}<version>\", for example \"person-detector{Separator}2.3.1\".");
            return false;
        }

        moduleVersion = new ModuleVersion(moduleId, version);
        return true;
    }

    /// <summary>Parses a <c>module_id@version</c> token or throws.</summary>
    /// <param name="value">The raw token.</param>
    /// <param name="fieldName">Wire name to report the failure against.</param>
    /// <returns>The parsed value.</returns>
    /// <exception cref="AiEventValidationException">The token is not a <c>module_id@version</c>.</exception>
    public static ModuleVersion Parse(string? value, string fieldName = "module_id_version")
    {
        if (!TryParse(value, fieldName, out var moduleVersion, out var error))
        {
            throw new AiEventValidationException(error!);
        }

        return moduleVersion;
    }

    /// <summary>Renders the value back into its single-token wire form.</summary>
    /// <returns>The <c>module_id@version</c> token.</returns>
    public override string ToString() => $"{ModuleId}{Separator}{Version}";
}
