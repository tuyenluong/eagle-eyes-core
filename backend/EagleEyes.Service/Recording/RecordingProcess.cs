using System.Diagnostics;
using EagleEyes.Core;

namespace EagleEyes.Service.Recording;

/// <summary>How a recording child process ended.</summary>
/// <param name="ExitCode">The process exit code.</param>
/// <param name="LastErrorLine">The last non-empty line it wrote to stderr, or null if it wrote none.</param>
public readonly record struct RecordingProcessExit(int ExitCode, string? LastErrorLine);

/// <summary>A running recording child process.</summary>
public interface IRecordingProcess : IAsyncDisposable
{
    /// <summary>When the process was started.</summary>
    DateTimeOffset StartedUtc { get; }

    /// <summary>Completes when the process has exited, however it ended.</summary>
    Task<RecordingProcessExit> Exited { get; }

    /// <summary>Kills the process and everything it started, then waits for it to be gone.</summary>
    /// <param name="cancellationToken">Cancels the wait, not the kill.</param>
    /// <returns>A task that completes once the process has exited.</returns>
    Task KillAsync(CancellationToken cancellationToken);
}

/// <summary>Starts the child process that records one camera.</summary>
public interface IRecordingProcessLauncher
{
    /// <summary>Starts the process.</summary>
    /// <param name="camera">The camera the process records, for diagnostics.</param>
    /// <param name="fileName">The executable.</param>
    /// <param name="arguments">The arguments, one entry per argument, passed without shell quoting.</param>
    /// <returns>The running process.</returns>
    IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments);
}

/// <summary>Launches recording processes with <see cref="Process"/>.</summary>
/// <param name="timeProvider">The clock that stamps the start time.</param>
public sealed class OsRecordingProcessLauncher(TimeProvider timeProvider) : IRecordingProcessLauncher
{
    /// <inheritdoc />
    public IRecordingProcess Start(CameraId camera, string fileName, IReadOnlyList<string> arguments)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);

        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        var handle = new OsRecordingProcess(process);
        process.ErrorDataReceived += (_, e) => handle.OnErrorLine(e.Data);
        try
        {
            process.Start();
        }
        catch
        {
            process.Dispose();
            throw;
        }

        handle.Begin(timeProvider.GetUtcNow());
        return handle;
    }

    private sealed class OsRecordingProcess(Process process) : IRecordingProcess
    {
        private string? _lastErrorLine;
        private Task<RecordingProcessExit>? _exited;

        public DateTimeOffset StartedUtc { get; private set; }

        public Task<RecordingProcessExit> Exited => _exited!;

        public void OnErrorLine(string? line)
        {
            if (!string.IsNullOrWhiteSpace(line)) Volatile.Write(ref _lastErrorLine, line.Trim());
        }

        public void Begin(DateTimeOffset startedUtc)
        {
            StartedUtc = startedUtc;
            process.BeginErrorReadLine();
            _exited = WaitAsync();
        }

        private async Task<RecordingProcessExit> WaitAsync()
        {
            // WaitForExitAsync also waits for stderr to reach end of file, so the last line is complete.
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            return new RecordingProcessExit(process.ExitCode, Volatile.Read(ref _lastErrorLine));
        }

        public async Task KillAsync(CancellationToken cancellationToken)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
                // Already exited.
            }

            await Exited.WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            if (!Exited.IsCompleted) await KillAsync(CancellationToken.None).ConfigureAwait(false);
            process.Dispose();
        }
    }
}
