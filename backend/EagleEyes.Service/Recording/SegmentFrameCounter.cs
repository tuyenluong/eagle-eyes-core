using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Recording;

/// <summary>Counts the video frames in a closed segment file.</summary>
public interface ISegmentFrameCounter
{
    /// <summary>Counts the frames of the first video stream.</summary>
    /// <param name="path">The segment file.</param>
    /// <param name="cancellationToken">Cancels the count.</param>
    /// <returns>The frame count, or null when it could not be read. Throws only on cancellation.</returns>
    Task<long?> CountFramesAsync(string path, CancellationToken cancellationToken);
}

/// <summary>
/// Counts frames with ffprobe by counting the packets of the first video stream, which reads the
/// container without decoding.
/// </summary>
public sealed class FfprobeSegmentFrameCounter : ISegmentFrameCounter
{
    /// <summary>How long one ffprobe run may take before it is killed.</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

    private readonly string _ffprobePath;
    private readonly TimeSpan _timeout;
    private readonly ILogger<FfprobeSegmentFrameCounter> _logger;

    /// <summary>Creates the counter from the recording options.</summary>
    /// <param name="options">Supplies <see cref="RecordingOptions.FfprobePath"/>.</param>
    /// <param name="logger">Receives a warning for each count that could not be read.</param>
    public FfprobeSegmentFrameCounter(IOptions<RecordingOptions> options, ILogger<FfprobeSegmentFrameCounter> logger)
        : this(options?.Value.FfprobePath ?? "ffprobe", DefaultTimeout, logger)
    {
    }

    /// <summary>Creates the counter for an explicit executable and time cap.</summary>
    /// <param name="ffprobePath">The ffprobe executable: a bare name resolved on PATH, or a full path.</param>
    /// <param name="timeout">How long one run may take before it is killed.</param>
    /// <param name="logger">Receives a warning for each count that could not be read.</param>
    public FfprobeSegmentFrameCounter(string ffprobePath, TimeSpan timeout, ILogger<FfprobeSegmentFrameCounter> logger)
    {
        ArgumentNullException.ThrowIfNull(logger);
        _ffprobePath = string.IsNullOrWhiteSpace(ffprobePath) ? "ffprobe" : ffprobePath;
        _timeout = timeout;
        _logger = logger;
    }

    /// <summary>The ffprobe arguments for one file, one entry per argument.</summary>
    /// <param name="path">The segment file.</param>
    /// <returns>The argument list.</returns>
    public static IReadOnlyList<string> Arguments(string path) =>
    [
        "-v", "error",
        "-select_streams", "v:0",
        "-count_packets",
        "-show_entries", "stream=nb_read_packets",
        "-of", "csv=p=0",
        path,
    ];

    /// <summary>
    /// Reads the packet count from ffprobe's output. An MPEG-TS file reports its stream once under the
    /// program and once on its own, so every non-empty line must hold the same whole number.
    /// </summary>
    /// <param name="output">The standard output of ffprobe.</param>
    /// <returns>The count, or null when the output holds no count or disagreeing counts.</returns>
    public static long? ParseOutput(string? output)
    {
        if (output is null) return null;
        long? count = null;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            if (!long.TryParse(line, NumberStyles.None, CultureInfo.InvariantCulture, out var value)) return null;
            if (count is not null && count != value) return null;
            count = value;
        }

        return count;
    }

    /// <inheritdoc />
    public async Task<long?> CountFramesAsync(string path, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var info = new ProcessStartInfo(_ffprobePath)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var argument in Arguments(path))
        {
            info.ArgumentList.Add(argument);
        }

        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            _logger.LogWarning("Frame count skipped for {Path}: ffprobe ({Ffprobe}) could not be started: {Error}", path, _ffprobePath, ex.Message);
            return null;
        }

        if (process is null)
        {
            _logger.LogWarning("Frame count skipped for {Path}: ffprobe ({Ffprobe}) could not be started", path, _ffprobePath);
            return null;
        }

        using (process)
        {
            process.StandardInput.Close();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(_timeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                cancellationToken.ThrowIfCancellationRequested();
                _logger.LogWarning("Frame count skipped for {Path}: ffprobe did not finish within {Timeout}", path, _timeout);
                return null;
            }

            if (process.ExitCode != 0)
            {
                _logger.LogWarning("Frame count skipped for {Path}: ffprobe exited with {ExitCode}: {Error}",
                    path, process.ExitCode, LastLine(stderr.Result));
                return null;
            }

            var count = ParseOutput(stdout.Result);
            if (count is null)
            {
                _logger.LogWarning("Frame count skipped for {Path}: ffprobe printed no readable count", path);
            }

            return count;
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // Already exited, or the kill was refused; the count is abandoned either way.
        }
    }

    private static string? LastLine(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
}
