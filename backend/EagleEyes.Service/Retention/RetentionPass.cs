using EagleEyes.Core;
using EagleEyes.Data;
using EagleEyes.Service.Clips;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Retention;

/// <summary>Reads the size and free space of the volume that holds a directory.</summary>
public interface IVolumeInfo
{
    /// <summary>Reads the volume state.</summary>
    /// <param name="directory">A directory on the volume.</param>
    /// <returns>Total and free bytes.</returns>
    VolumeState Read(string directory);
}

/// <summary>Reads the volume through <see cref="DriveInfo"/>.</summary>
public sealed class DriveVolumeInfo : IVolumeInfo
{
    /// <inheritdoc />
    public VolumeState Read(string directory)
    {
        var drive = new DriveInfo(Path.GetFullPath(directory));
        return new VolumeState(drive.TotalSize, drive.AvailableFreeSpace);
    }
}

/// <summary>Row access for retention: the closed segment rows, and removing one.</summary>
public interface IRetentionSegmentStore
{
    /// <summary>Loads the closed segments (those with an end time).</summary>
    Task<IReadOnlyList<RetentionCandidate>> LoadAsync(CancellationToken cancellationToken);

    /// <summary>Deletes one row by id; a row already gone is fine.</summary>
    Task DeleteAsync(long id, CancellationToken cancellationToken);
}

/// <summary>Reads and deletes <c>recording_segments</c> rows through a short-lived context per call.</summary>
public sealed class DbRetentionSegmentStore(DbContextOptions<EagleEyesDbContext> options) : IRetentionSegmentStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<RetentionCandidate>> LoadAsync(CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var rows = await db.RecordingSegments.AsNoTracking()
            .Where(s => s.EndedAt != null)
            .Select(s => new { s.RecordingSegmentId, s.CameraId, s.Path, s.StartedAt, s.EndedAt, s.SizeBytes })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        // A ring age counts only for a camera whose effective mode is Hybrid (camera override, else site mode).
        var rings = (await db.Cameras.AsNoTracking()
                .Where(c => c.RingRetentionMinutes != null)
                .Select(c => new { c.CameraId, c.RingRetentionMinutes, c.RecordingModeOverride, SiteMode = c.Site!.RecordingMode })
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .Where(c => RecordingModes.Effective(c.RecordingModeOverride, c.SiteMode) == RecordingMode.Hybrid)
            .ToDictionary(c => c.CameraId, c => c.RingRetentionMinutes!.Value, StringComparer.Ordinal);
        return rows
            .Select(s => new RetentionCandidate(s.RecordingSegmentId, s.CameraId, s.Path, s.StartedAt, s.EndedAt!.Value, s.SizeBytes,
                rings.TryGetValue(s.CameraId, out var minutes) ? minutes : null))
            .ToList();
    }

    /// <inheritdoc />
    public async Task DeleteAsync(long id, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        await db.RecordingSegments.Where(s => s.RecordingSegmentId == id)
            .ExecuteDeleteAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>What one retention pass did.</summary>
/// <param name="DeletedByAge">Segments deleted for age.</param>
/// <param name="DeletedByVolume">Segments deleted for volume.</param>
/// <param name="RowsHealed">Rows removed because their file was already gone.</param>
/// <param name="Failures">Files that could not be deleted; their rows were kept.</param>
/// <param name="VolumeTargetReached">False when the volume is still above the low-water mark after the plan.</param>
/// <param name="DeletedByRingCap">Segments deleted because a ring camera was over its byte cap.</param>
/// <param name="SkippedLeased">Planned deletions skipped because an in-flight clip cut was reading the file; the next pass retries them.</param>
public sealed record RetentionPassResult(int DeletedByAge, int DeletedByVolume, int RowsHealed, int Failures, bool VolumeTargetReached, int SkippedLeased = 0, int DeletedByRingCap = 0);

/// <summary>One retention pass: heal missing-file rows, plan, then delete files and rows.</summary>
public sealed class RetentionPass(
    IRetentionSegmentStore store,
    IVolumeInfo volume,
    IOptions<RecordingOptionsRoot> root,
    IOptions<RetentionOptions> options,
    ILogger<RetentionPass> logger,
    SegmentLeases? leases = null,
    RetentionMetrics? metrics = null)
{
    /// <summary>Runs one pass.</summary>
    /// <param name="now">The current UTC time.</param>
    /// <param name="cancellationToken">Cancels the pass between segments.</param>
    /// <returns>The counts.</returns>
    public async Task<RetentionPassResult> RunOnceAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var opts = options.Value;
        var segmentRoot = root.Value.OutputRoot;
        var rows = await store.LoadAsync(cancellationToken).ConfigureAwait(false);

        // Heal: a row whose file is gone is removed first, so the planner never counts its bytes.
        // Only rows under the segment root are healed; anything else is not ours to judge.
        var healed = 0;
        var live = new List<RetentionCandidate>();
        foreach (var row in rows)
        {
            if (RetentionPlanner.IsUnder(row.Path, segmentRoot) && !File.Exists(row.Path))
            {
                await store.DeleteAsync(row.Id, cancellationToken).ConfigureAwait(false);
                healed++;
                Log(row, "Missing");
            }
            else
            {
                live.Add(row);
            }
        }

        var plan = RetentionPlanner.Plan(live, now, volume.Read(segmentRoot), opts, segmentRoot);

        int byAge = 0, byVolume = 0, byCap = 0, failures = 0, skipped = 0;
        var removed = new HashSet<long>();
        foreach (var deletion in plan.Deletions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var segment = deletion.Segment;

            // File first, then row. A crash between the two leaves a row whose file is gone, and the
            // heal step above removes every such row on the next pass, so the index heals itself.
            // Row first would leave an orphan file that the recorder's startup sweep would index again.
            try
            {
                // A file under an in-flight clip cut is left alone; the lease check and the delete are one step.
                if (leases is null)
                {
                    File.Delete(segment.Path); // a file already missing is not an error: it counts as deleted
                }
                else if (!leases.TryDeleteUnleased(segment.Path, () => File.Delete(segment.Path)))
                {
                    skipped++;
                    continue;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures++;
                logger.LogWarning(ex, "Retention could not delete {File} of camera {Camera}; row kept", Path.GetFileName(segment.Path), segment.CameraId);
                continue;
            }

            await store.DeleteAsync(segment.Id, cancellationToken).ConfigureAwait(false);
            removed.Add(segment.Id);
            Log(segment, deletion.Reason.ToString());
            if (deletion.Reason == RetentionReason.Age) byAge++;
            else if (deletion.Reason == RetentionReason.RingCap) byCap++;
            else byVolume++;
        }

        // What a ring camera still holds: its rows that survived this pass (skipped and failed deletions stay on disk).
        metrics?.Publish(live.Where(r => r.RingMinutes is not null && !removed.Contains(r.Id))
            .GroupBy(r => r.CameraId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.SizeBytes), StringComparer.Ordinal));

        return new RetentionPassResult(byAge, byVolume, healed, failures, plan.VolumeTargetReached, skipped, byCap);
    }

    private void Log(RetentionCandidate row, string reason) =>
        logger.LogInformation("Retention deleted camera {Camera} file {File} reason {Reason}", row.CameraId, Path.GetFileName(row.Path), reason);
}

/// <summary>Just the output root from the "Recording" section, read without validating the rest.</summary>
public sealed class RecordingOptionsRoot
{
    /// <summary>The directory segment files live under.</summary>
    public string OutputRoot { get; set; } = "";
}

/// <summary>Runs <see cref="RetentionPass"/> on a timer when retention is enabled.</summary>
public sealed class RetentionHostedService(
    bool enabled,
    int intervalSeconds,
    Func<RetentionPass> pass,
    TimeProvider time,
    ILogger<RetentionHostedService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(intervalSeconds), time);
        do
        {
            try
            {
                var r = await pass().RunOnceAsync(time.GetUtcNow(), stoppingToken).ConfigureAwait(false);
                logger.LogInformation(
                    "Retention pass: {Age} by age, {Volume} by volume, {Healed} healed, {Failures} failed, target reached {Reached}",
                    r.DeletedByAge, r.DeletedByVolume, r.RowsHealed, r.Failures, r.VolumeTargetReached);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Retention pass failed; the next pass will try again");
            }
        }
        while (await WaitAsync(timer, stoppingToken).ConfigureAwait(false));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
