using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;

namespace EagleEyes.Service.Recording;

/// <summary>Who a process is, beyond its pid, so a reused pid is not mistaken for it.</summary>
/// <param name="ProcessId">The pid.</param>
/// <param name="StartTimeUtc">When the operating system says the process started.</param>
/// <param name="Name">The process name, as the operating system reports it.</param>
public readonly record struct RecordedProcessIdentity(int ProcessId, DateTimeOffset StartTimeUtc, string Name)
{
    // Start times read back from the operating system can differ by clock-tick rounding.
    private static readonly TimeSpan StartTimeTolerance = TimeSpan.FromSeconds(1);

    /// <summary>Whether <paramref name="other"/> is the same process as this one.</summary>
    /// <param name="other">The process seen now.</param>
    /// <returns>True when pid and name match and the start times agree within a second.</returns>
    public bool Matches(RecordedProcessIdentity other) =>
        ProcessId == other.ProcessId
        && string.Equals(Name, other.Name, StringComparison.Ordinal)
        && (StartTimeUtc - other.StartTimeUtc).Duration() <= StartTimeTolerance;
}

/// <summary>The operating-system calls the pid file needs, as a seam so tests can fake them.</summary>
public interface IRecordingProcessInspector
{
    /// <summary>Describes a running process.</summary>
    /// <param name="processId">The pid.</param>
    /// <returns>Its identity, or null if no process with that pid is running.</returns>
    RecordedProcessIdentity? Describe(int processId);

    /// <summary>Kills a process and everything it started, then waits for it to be gone.</summary>
    /// <param name="processId">The pid.</param>
    /// <param name="cancellationToken">Cancels the wait, not the kill.</param>
    /// <returns>A task that completes once the process has exited.</returns>
    Task KillTreeAsync(int processId, CancellationToken cancellationToken);
}

/// <summary>Inspects and kills processes with <see cref="Process"/>.</summary>
public sealed class OsRecordingProcessInspector : IRecordingProcessInspector
{
    /// <summary>The shared instance; it holds no state.</summary>
    public static OsRecordingProcessInspector Instance { get; } = new();

    /// <inheritdoc />
    public RecordedProcessIdentity? Describe(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited) return null;
            return new RecordedProcessIdentity(
                processId,
                new DateTimeOffset(process.StartTime.ToUniversalTime(), TimeSpan.Zero),
                process.ProcessName);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            // Not running, or gone between the lookup and the read.
            return null;
        }
    }

    /// <inheritdoc />
    public async Task KillTreeAsync(int processId, CancellationToken cancellationToken)
    {
        Process process;
        try
        {
            process = Process.GetProcessById(processId);
        }
        catch (ArgumentException)
        {
            return;
        }

        using (process)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// The file that names the recording process writing one camera's folder, so a service that died
/// without stopping it can find and kill it on the next start instead of starting a second one.
/// </summary>
/// <remarks>
/// It lives in the camera's own output folder because that folder is exactly what the process
/// writes to: one file per writer, removed with the folder, and the leading dot keeps it out of
/// segment listings. It holds the pid, the start time and the process name; a process is only
/// killed when all three still match, so a pid reused by an unrelated process is left alone.
/// </remarks>
public sealed class RecordingPidFile
{
    /// <summary>The file name inside the camera's output folder.</summary>
    public const string FileName = ".recorder.pid";

    // Bounds how long a start waits for an orphan to die; a start must not hang on it.
    private static readonly TimeSpan KillTimeout = TimeSpan.FromSeconds(10);

    private readonly IRecordingProcessInspector _inspector;
    private readonly ILogger _logger;

    /// <summary>Creates the pid file handle. Nothing is read or written until called.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="inspector">Looks processes up and kills them.</param>
    /// <param name="logger">The logger.</param>
    public RecordingPidFile(string path, IRecordingProcessInspector inspector, ILogger logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        Path = path;
        _inspector = inspector ?? throw new ArgumentNullException(nameof(inspector));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The full path of the file.</summary>
    public string Path { get; }

    /// <summary>The pid file for a camera's output folder.</summary>
    /// <param name="cameraFolder">The folder the camera's segments are written to.</param>
    /// <param name="inspector">Looks processes up and kills them.</param>
    /// <param name="logger">The logger.</param>
    /// <returns>The pid file.</returns>
    public static RecordingPidFile ForFolder(string cameraFolder, IRecordingProcessInspector inspector, ILogger logger) =>
        new(System.IO.Path.Combine(cameraFolder, FileName), inspector, logger);

    /// <summary>
    /// Kills the process a previous run left recording, if the file names one that is still running
    /// as recorded, then removes the file. Never throws except for cancellation.
    /// </summary>
    /// <param name="cancellationToken">Cancels the wait for the old process to exit.</param>
    /// <returns>A task that completes once no recorded process is running.</returns>
    public async Task ReclaimAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(Path)) return;
            var recorded = Parse(await File.ReadAllTextAsync(Path, cancellationToken).ConfigureAwait(false));
            if (recorded is not { } identity)
            {
                _logger.LogWarning("Removing unreadable recorder pid file {Path}", Path);
            }
            else if (_inspector.Describe(identity.ProcessId) is { } current && identity.Matches(current))
            {
                _logger.LogWarning(
                    "Killing recording process {Pid} ({Name}) left running by a previous run, from {Path}",
                    identity.ProcessId, identity.Name, Path);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(KillTimeout);
                await _inspector.KillTreeAsync(identity.ProcessId, timeout.Token).ConfigureAwait(false);
            }
            else
            {
                _logger.LogInformation(
                    "Removing stale recorder pid file {Path}: process {Pid} is not running as recorded",
                    Path, identity.ProcessId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Could not reclaim the recording process named in {Path}", Path);
        }

        Delete();
    }

    /// <summary>Records the running process. Logs and carries on if it cannot.</summary>
    /// <param name="processId">The pid of the process just started.</param>
    public void Write(int processId)
    {
        try
        {
            if (_inspector.Describe(processId) is not { } identity) return;
            var temp = Path + ".tmp";
            File.WriteAllText(temp, Format(identity));
            File.Move(temp, Path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not write the recorder pid file {Path}", Path);
        }
    }

    /// <summary>Removes the file. Logs and carries on if it cannot.</summary>
    public void Delete()
    {
        try
        {
            File.Delete(Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(ex, "Could not delete the recorder pid file {Path}", Path);
        }
    }

    internal static string Format(RecordedProcessIdentity identity) =>
        string.Create(
            CultureInfo.InvariantCulture,
            $"pid={identity.ProcessId}\nstarted={identity.StartTimeUtc.UtcTicks}\nname={identity.Name}\n");

    internal static RecordedProcessIdentity? Parse(string text)
    {
        int? pid = null;
        long? started = null;
        string? name = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var equals = line.IndexOf('=', StringComparison.Ordinal);
            if (equals <= 0) return null;
            var value = line[(equals + 1)..];
            switch (line[..equals])
            {
                case "pid" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 0:
                    pid = p;
                    break;
                case "started" when long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var t)
                    && t <= DateTimeOffset.MaxValue.UtcTicks:
                    started = t;
                    break;
                case "name" when value.Length > 0:
                    name = value;
                    break;
                default:
                    return null;
            }
        }

        return pid is { } id && started is { } ticks && name is not null
            ? new RecordedProcessIdentity(id, new DateTimeOffset(ticks, TimeSpan.Zero), name)
            : null;
    }
}
