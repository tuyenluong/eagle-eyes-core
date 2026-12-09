using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace EagleEyes.Service.Clips;

/// <summary>A cut clip.</summary>
/// <param name="Path">The mp4 file.</param>
/// <param name="StoredStart">The wall-clock time of the first stored frame, which is never later than the requested start.</param>
/// <param name="Duration">The duration read back from the output.</param>
public sealed record CutClip(string Path, DateTimeOffset StoredStart, TimeSpan Duration);

/// <summary>Cuts a planned clip out of segment files with stream copy.</summary>
/// <remarks>
/// A single file uses <c>-ss</c> before <c>-i</c>. Several files use the concat demuxer with per-file
/// <c>inpoint</c> and <c>outpoint</c>, because <c>-ss</c> before a concat input is silently ignored with
/// <c>-c copy</c>; those points are absolute timestamps in each file, so the file's start_time is added.
/// With copy the stored start must be the previous keyframe. The container's own seek does not
/// guarantee that: on MPEG-TS both <c>-ss</c> and <c>inpoint</c> were measured to start at the requested
/// point or after the keyframe, not before it. The keyframe is therefore read from the source with
/// ffprobe and used as the in point, so the stored start is exact and never late.
/// </remarks>
public sealed class FfmpegClipCutter
{
    private readonly string _ffmpeg;
    private readonly string _ffprobe;

    /// <summary>Creates the cutter.</summary>
    /// <param name="ffmpegPath">The ffmpeg executable.</param>
    /// <param name="ffprobePath">The ffprobe executable.</param>
    public FfmpegClipCutter(string ffmpegPath = "ffmpeg", string ffprobePath = "ffprobe")
    {
        _ffmpeg = ffmpegPath;
        _ffprobe = ffprobePath;
    }

    /// <summary>Executes a plan into an mp4.</summary>
    /// <param name="entries">The plan's entries, in order.</param>
    /// <param name="outputPath">The mp4 to write; replaced if present.</param>
    /// <param name="cancellationToken">Cancels the cut.</param>
    /// <returns>The clip with its true stored start.</returns>
    public async Task<CutClip> CutAsync(IReadOnlyList<ClipPlanEntry> entries, string outputPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entries);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        if (entries.Count == 0) throw new ArgumentException("The plan has no files.", nameof(entries));

        var first = entries[0];
        var firstStart = await StartTimeAsync(first.Path, cancellationToken).ConfigureAwait(false);
        var keyframe = await KeyframeAtOrBeforeAsync(first.Path, firstStart + first.In.TotalSeconds, cancellationToken).ConfigureAwait(false);
        var firstIn = TimeSpan.FromSeconds(keyframe - firstStart);
        var storedStart = first.StartedAt + firstIn;

        string? list = null;
        try
        {
            List<string> args = ["-hide_banner", "-nostdin", "-loglevel", "error", "-y"];
            if (entries.Count == 1)
            {
                args.AddRange(["-ss", Seconds(firstIn.TotalSeconds), "-i", first.Path]);
                if (!first.ToEnd) args.AddRange(["-t", Seconds((first.Out - firstIn).TotalSeconds)]);
            }
            else
            {
                var text = new StringBuilder();
                foreach (var entry in entries)
                {
                    var start = entry == first ? firstStart : await StartTimeAsync(entry.Path, cancellationToken).ConfigureAwait(false);
                    text.Append("file '").Append(entry.Path.Replace("'", "'\\''", StringComparison.Ordinal)).Append("'\n");
                    var inPoint = entry == first ? firstIn : entry.In;
                    if (inPoint > TimeSpan.Zero) text.Append("inpoint ").Append(Seconds(start + inPoint.TotalSeconds)).Append('\n');
                    if (!entry.ToEnd) text.Append("outpoint ").Append(Seconds(start + entry.Out.TotalSeconds)).Append('\n');
                }

                list = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "eagleeyes-concat-" + Guid.NewGuid().ToString("N") + ".txt");
                await File.WriteAllTextAsync(list, text.ToString(), cancellationToken).ConfigureAwait(false);
                args.AddRange(["-f", "concat", "-safe", "0", "-i", list]);
            }

            args.AddRange(["-map", "0:v:0", "-c", "copy", "-movflags", "+faststart", outputPath]);
            await RunAsync(_ffmpeg, args, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (list is not null) File.Delete(list);
        }

        var duration = double.Parse(
            (await RunAsync(_ffprobe, ["-v", "error", "-show_entries", "format=duration", "-of", "csv=p=0", outputPath], cancellationToken).ConfigureAwait(false)).Trim(),
            CultureInfo.InvariantCulture);
        return new CutClip(outputPath, storedStart, TimeSpan.FromSeconds(duration));
    }

    /// <summary>Writes one JPEG of the frame at an offset into a segment file.</summary>
    /// <remarks><c>-ss</c> is placed after the input, so the frame is decoded to the exact time rather than the previous keyframe.</remarks>
    /// <param name="segmentPath">The segment file.</param>
    /// <param name="offset">The offset from the start of the segment.</param>
    /// <param name="outputPath">The JPEG to write; replaced if present.</param>
    /// <param name="cancellationToken">Cancels the extraction.</param>
    /// <returns>A task that completes when the file is written.</returns>
    public async Task ExtractSnapshotAsync(string segmentPath, TimeSpan offset, string outputPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(segmentPath);
        ArgumentException.ThrowIfNullOrEmpty(outputPath);
        try
        {
            await SnapshotAtAsync(segmentPath, offset, outputPath, cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException) when (offset > TimeSpan.Zero)
        {
            // Constraint: an offset inside the last frame interval of a file is past that frame's start time, and with
            // output seeking (-ss after -i) ffmpeg drops every frame before it, so it writes nothing. The frame on screen
            // at that moment is the file's last frame. Seek half a second earlier and let the image2 muxer overwrite the
            // JPEG (-update 1) with every later frame, so the file ends up holding the segment's last frame.
            var earlier = offset - TimeSpan.FromSeconds(0.5);
            await RunAsync(_ffmpeg,
                ["-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", segmentPath, "-ss", Seconds(earlier < TimeSpan.Zero ? 0 : earlier.TotalSeconds), "-update", "1", "-q:v", "3", outputPath],
                cancellationToken).ConfigureAwait(false);
        }
    }

    private Task SnapshotAtAsync(string segmentPath, TimeSpan offset, string outputPath, CancellationToken cancellationToken) =>
        RunAsync(_ffmpeg,
            ["-hide_banner", "-nostdin", "-loglevel", "error", "-y", "-i", segmentPath, "-ss", Seconds(offset.TotalSeconds), "-frames:v", "1", "-q:v", "3", outputPath],
            cancellationToken);

    private async Task<double> StartTimeAsync(string path, CancellationToken ct)
    {
        var text = await RunAsync(_ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "stream=start_time", "-of", "csv=p=0", path], ct).ConfigureAwait(false);
        return double.Parse(text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0], CultureInfo.InvariantCulture);
    }

    private async Task<double> KeyframeAtOrBeforeAsync(string path, double absolute, CancellationToken ct)
    {
        var text = await RunAsync(_ffprobe, ["-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,flags", "-of", "csv=p=0", path], ct).ConfigureAwait(false);
        double? best = null;
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = line.Split(',');
            if (parts.Length < 2 || !parts[1].StartsWith('K')) continue;
            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var pts)) continue;
            if (pts <= absolute + 0.0005 && (best is null || pts > best)) best = pts;
        }

        return best ?? absolute;
    }

    private static string Seconds(double value) => value.ToString("0.######", CultureInfo.InvariantCulture);

    private static async Task<string> RunAsync(string exe, IReadOnlyList<string> args, CancellationToken ct)
    {
        var info = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) info.ArgumentList.Add(a);
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{exe} could not be started.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(ct);
        var stderr = process.StandardError.ReadToEndAsync(ct);
        try
        {
            await process.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        var output = await stdout.ConfigureAwait(false);
        var error = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0) throw new InvalidOperationException($"{exe} exited with {process.ExitCode}: {error.Trim()}");
        return output;
    }
}
