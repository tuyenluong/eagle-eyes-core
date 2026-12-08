namespace EagleEyes.Core;

/// <summary>
/// The version of a seam contract, as declared by whatever is plugged into it.
/// </summary>
/// <remarks>
/// The Integration Contract's design decision is "Every seam carries a version ... A seam without a
/// version is a seam where drift is invisible." The note names a version for the seams that cross a
/// network: <c>config_version</c>, <c>module_id@version</c>, the <c>.proto</c> package. The four
/// seams below are in-process interfaces, so they carry this one instead: it catches a component
/// built against an older shape of the interface being loaded next to a newer monolith, which on an
/// on-premise site is a real event, because a customer's machine is updated by hand.
/// </remarks>
/// <param name="Value">The version number. Starts at 1 and only goes up.</param>
public readonly record struct SeamVersion(int Value)
{
    /// <summary>Renders the version the way the error messages read, for example <c>v1</c>.</summary>
    /// <returns>The version with a leading "v".</returns>
    public override string ToString() => $"v{Value}";
}

/// <summary>
/// Implemented by every seam in this project, so that no seam can be implemented without declaring
/// which version of the contract it was built against.
/// </summary>
public interface ISeam
{
    /// <summary>
    /// The version of the seam contract this implementation speaks. Compare it against the
    /// <c>CurrentVersion</c> constant on the seam interface, through
    /// <see cref="SeamCompatibility.EnsureSupported{TSeam}"/>, before using the implementation.
    /// </summary>
    SeamVersion Version { get; }
}

/// <summary>
/// Thrown when something plugged into a seam declares a version this build cannot work with.
/// </summary>
public sealed class UnsupportedSeamVersionException : Exception
{
    /// <summary>Creates the exception for a rejected seam implementation.</summary>
    /// <param name="seamName">The seam that was being wired up, for example <c>IObjectStore</c>.</param>
    /// <param name="implementationName">The type that was offered.</param>
    /// <param name="actual">The version it declared.</param>
    /// <param name="supported">The version this build understands.</param>
    public UnsupportedSeamVersionException(
        string seamName,
        string implementationName,
        SeamVersion actual,
        SeamVersion supported)
        : base($"Seam '{seamName}': '{implementationName}' declares contract version {actual}, but this build only speaks {supported}. " +
               "Refusing to use it; an unknown version means the two sides disagree about the shape of the calls, and guessing would fail later and further away. " +
               "Update the component or this build so the versions match.")
    {
        SeamName = seamName;
        ImplementationName = implementationName;
        ActualVersion = actual;
        SupportedVersion = supported;
    }

    /// <summary>The seam that was being wired up.</summary>
    public string SeamName { get; }

    /// <summary>The type that was offered.</summary>
    public string ImplementationName { get; }

    /// <summary>The version it declared.</summary>
    public SeamVersion ActualVersion { get; }

    /// <summary>The version this build understands.</summary>
    public SeamVersion SupportedVersion { get; }
}

/// <summary>
/// The one gate every seam implementation passes through before it is used. It exists so that an
/// unknown version is rejected with a clear error instead of being silently accepted.
/// </summary>
public static class SeamCompatibility
{
    /// <summary>Throws unless the implementation declares exactly the version this build speaks.</summary>
    /// <typeparam name="TSeam">The seam interface, used for the name in the error.</typeparam>
    /// <param name="seam">The implementation about to be used.</param>
    /// <param name="supportedVersion">
    /// The version this build speaks, which is the <c>CurrentVersion</c> constant on the seam
    /// interface.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="seam"/> is null.</exception>
    /// <exception cref="UnsupportedSeamVersionException">The declared version is not the supported one.</exception>
    public static void EnsureSupported<TSeam>(TSeam seam, int supportedVersion)
        where TSeam : ISeam
    {
        ArgumentNullException.ThrowIfNull(seam);
        var supported = new SeamVersion(supportedVersion);
        if (seam.Version != supported)
        {
            throw new UnsupportedSeamVersionException(
                typeof(TSeam).Name,
                seam.GetType().Name,
                seam.Version,
                supported);
        }
    }
}
