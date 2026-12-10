namespace EagleEyes.Service.Retention;

/// <summary>A recorded segment that retention may consider.</summary>
/// <param name="Id">The index row id.</param>
/// <param name="CameraId">The camera that recorded it.</param>
/// <param name="Path">The full path of the file.</param>
/// <param name="StartedAt">When the segment started.</param>
/// <param name="EndedAt">When the segment ended.</param>
/// <param name="SizeBytes">The file size.</param>
/// <param name="RingMinutes">The camera's ring age in minutes when it is a Hybrid ring camera; null otherwise.</param>
public sealed record RetentionCandidate(
    long Id,
    string CameraId,
    string Path,
    DateTimeOffset StartedAt,
    DateTimeOffset EndedAt,
    long SizeBytes,
    int? RingMinutes = null);

/// <summary>The state of the volume that holds the segment root.</summary>
/// <param name="TotalBytes">The volume size.</param>
/// <param name="FreeBytes">The free bytes.</param>
public readonly record struct VolumeState(long TotalBytes, long FreeBytes);

/// <summary>Why a segment is to be deleted.</summary>
public enum RetentionReason
{
    /// <summary>The segment ended before the maximum age.</summary>
    Age,

    /// <summary>The volume is above the high-water mark.</summary>
    Volume,

    /// <summary>A Hybrid ring camera holds more than its byte cap.</summary>
    RingCap,
}

/// <summary>One planned deletion.</summary>
/// <param name="Segment">The segment to delete.</param>
/// <param name="Reason">Why.</param>
public sealed record PlannedDeletion(RetentionCandidate Segment, RetentionReason Reason);

/// <summary>The outcome of planning.</summary>
/// <param name="Deletions">The deletions, age first, then volume oldest first.</param>
/// <param name="VolumeTargetReached">False when candidates ran out while the volume was still above the low-water mark.</param>
public sealed record RetentionPlan(IReadOnlyList<PlannedDeletion> Deletions, bool VolumeTargetReached);

/// <summary>Decides which segments to delete. Pure: no file, clock or database access.</summary>
public static class RetentionPlanner
{
    /// <summary>Plans the deletions.</summary>
    /// <param name="candidates">The segments with an index row.</param>
    /// <param name="now">The current UTC time.</param>
    /// <param name="volume">The volume state.</param>
    /// <param name="options">The retention policy.</param>
    /// <param name="segmentRoot">The directory segment files live under; anything outside it is never planned.</param>
    /// <returns>The plan.</returns>
    public static RetentionPlan Plan(
        IEnumerable<RetentionCandidate> candidates,
        DateTimeOffset now,
        VolumeState volume,
        RetentionOptions options,
        string segmentRoot)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(segmentRoot);
        if (volume.TotalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(volume), "The volume total must be positive.");
        }

        if (volume.FreeBytes < 0 || volume.FreeBytes > volume.TotalBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(volume), "The free bytes must be between 0 and the total.");
        }

        // A path outside the segment root is a clip or snapshot (or a stray row): never planned.
        var eligible = candidates.Where(c => IsUnder(c.Path, segmentRoot)).ToList();

        // The newest row of each camera is never deleted: the recorder may be writing next to it.
        var newestIds = eligible
            .GroupBy(c => c.CameraId, StringComparer.Ordinal)
            .Select(g => g.OrderByDescending(c => c.StartedAt).ThenByDescending(c => c.Id).First().Id)
            .ToHashSet();
        var deletable = eligible.Where(c => !newestIds.Contains(c.Id)).ToList();

        var cutoff = now - options.MaxAge;
        var deletions = new List<PlannedDeletion>();
        var used = volume.TotalBytes - volume.FreeBytes;

        // A ring camera keeps its segments for its own age; the global age still caps it. Everything else uses the global age.
        var aged = deletable
            .Where(c => c.EndedAt < (c.RingMinutes is { } ring ? Max(cutoff, now - TimeSpan.FromMinutes(ring)) : cutoff))
            .OrderBy(c => c.StartedAt).ThenBy(c => c.Id)
            .ToList();
        foreach (var segment in aged)
        {
            deletions.Add(new PlannedDeletion(segment, RetentionReason.Age));
            used -= segment.SizeBytes;
        }

        var agedIds = aged.Select(c => c.Id).ToHashSet();

        // Proposal: a per-camera byte cap on the ring (RingMaxBytesPerCamera). Applies only to ring cameras, after the age rule,
        // oldest first, and never to the camera's newest row (the recorder may be writing it); that row still counts toward the bytes.
        if (options.RingMaxBytesPerCamera is > 0 and var cap)
        {
            foreach (var camera in eligible.Where(c => c.RingMinutes is not null).GroupBy(c => c.CameraId, StringComparer.Ordinal))
            {
                var held = camera.Where(c => !agedIds.Contains(c.Id)).ToList();
                var bytes = held.Sum(c => c.SizeBytes);
                foreach (var segment in held.Where(c => !newestIds.Contains(c.Id)).OrderBy(c => c.StartedAt).ThenBy(c => c.Id))
                {
                    if (bytes <= cap)
                    {
                        break;
                    }

                    deletions.Add(new PlannedDeletion(segment, RetentionReason.RingCap));
                    agedIds.Add(segment.Id);
                    bytes -= segment.SizeBytes;
                    used -= segment.SizeBytes;
                }
            }
        }

        if (used * 100 > (long)options.HighWaterPercent * volume.TotalBytes)
        {
            var byVolume = deletable
                .Where(c => !agedIds.Contains(c.Id))
                .OrderBy(c => c.StartedAt).ThenBy(c => c.Id);
            foreach (var segment in byVolume)
            {
                if (used * 100 <= (long)options.LowWaterPercent * volume.TotalBytes)
                {
                    break;
                }

                deletions.Add(new PlannedDeletion(segment, RetentionReason.Volume));
                used -= segment.SizeBytes;
            }

            return new RetentionPlan(deletions, used * 100 <= (long)options.LowWaterPercent * volume.TotalBytes);
        }

        return new RetentionPlan(deletions, true);
    }

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    /// <summary>True when <paramref name="path"/> lies strictly inside <paramref name="root"/> once both are normalised (so <c>..</c> cannot escape).</summary>
    internal static bool IsUnder(string path, string root)
    {
        if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(root))
        {
            return false;
        }

        string fullPath, fullRoot;
        try
        {
            fullPath = Path.GetFullPath(path);
            fullRoot = Path.GetFullPath(root).TrimEnd('/', '\\');
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or System.Security.SecurityException)
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullPath.StartsWith(fullRoot, comparison) || fullPath.Length == fullRoot.Length)
        {
            return false;
        }

        return fullPath[fullRoot.Length] is '/' or '\\';
    }
}
