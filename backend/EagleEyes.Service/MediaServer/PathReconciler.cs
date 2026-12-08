using EagleEyes.Core;
using EagleEyes.Service.Cameras;
using Microsoft.Extensions.Configuration;

namespace EagleEyes.Service.MediaServer;

/// <summary>What one reconcile pass did. Names only; never URLs.</summary>
public sealed record ReconcileReport(
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Updated,
    IReadOnlyList<string> Unchanged,
    IReadOnlyList<string> RemovedOrphans,
    IReadOnlyList<string> Problems);

/// <summary>Makes MediaMTX match the configured cameras: add what is missing, fix what is wrong, remove orphans.</summary>
public sealed class PathReconciler(
    MediaMtxClient media,
    ICameraSource cameras,
    IConfiguration configuration,
    ILogger<PathReconciler> logger)
{
    /// <summary>MediaMTX's built-in catch-all entry; not ours to manage.</summary>
    private const string DefaultPathName = "all_others";

    // Limitation: MediaMTX returns credentials redacted, so a changed username or password with an
    // unchanged URL cannot be seen here and is not repaired by a pass. Re-add the path to apply it.

    /// <summary>Runs one pass. Throws if MediaMTX is unreachable (the caller retries).</summary>
    public async Task<ReconcileReport> ReconcileAsync(CancellationToken cancellationToken)
    {
        var (desired, problems) = DesiredPaths.Build(await cameras.ListAsync(cancellationToken), configuration);
        var existing = (await media.ListConfiguredPathsAsync(cancellationToken))
            .Where(p => p.Name != DefaultPathName && !p.Name.StartsWith('~'))
            .ToDictionary(p => p.Name, StringComparer.Ordinal);

        List<string> added = [], updated = [], unchanged = [], removed = [];
        foreach (var want in desired)
        {
            var name = want.Camera.Value;
            if (!existing.TryGetValue(name, out var have))
            {
                await media.AddOrUpdatePathAsync(want.Camera, want.Source, want.SourceOnDemand, cancellationToken);
                added.Add(name);
            }
            else if (!string.Equals(MediaMtxClient.StripUserInfo(have.Source), MediaMtxClient.StripUserInfo(want.Source.OriginalString), StringComparison.Ordinal) || have.SourceOnDemand != want.SourceOnDemand)
            {
                await media.AddOrUpdatePathAsync(want.Camera, want.Source, want.SourceOnDemand, cancellationToken);
                updated.Add(name);
            }
            else
            {
                unchanged.Add(name);
            }
        }

        var wanted = desired.Select(d => d.Camera.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var orphan in existing.Keys.Where(n => !wanted.Contains(n)))
        {
            await media.RemovePathAsync(new CameraId(orphan), cancellationToken);
            removed.Add(orphan);
        }

        foreach (var problem in problems)
        {
            logger.LogWarning("{Problem}", problem);
        }
        if (added.Count + updated.Count + removed.Count > 0)
        {
            logger.LogInformation("Reconciled MediaMTX: added [{Added}], updated [{Updated}], removed orphans [{Removed}]",
                string.Join(",", added), string.Join(",", updated), string.Join(",", removed));
        }
        return new ReconcileReport(added, updated, unchanged, removed, problems);
    }
}

/// <summary>Runs <see cref="PathReconciler"/> at startup and then periodically, so a MediaMTX restart or a late start heals itself.</summary>
public sealed class MediaServerReconcileService(
    PathReconciler reconciler,
    Microsoft.Extensions.Options.IOptions<MediaServerOptions> options,
    ILogger<MediaServerReconcileService> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ReconcileEnabled)
        {
            logger.LogInformation("MediaServer reconcile loop is disabled.");
            return;
        }
        using var timer = new PeriodicTimer(options.Value.ReconcileInterval);
        do
        {
            try
            {
                await reconciler.ReconcileAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("MediaMTX reconcile failed, will retry in {Interval}: {Message}", options.Value.ReconcileInterval, ex.Message);
            }
        }
        while (await WaitAsync(timer, stoppingToken));
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken token)
    {
        try { return await timer.WaitForNextTickAsync(token); }
        catch (OperationCanceledException) { return false; }
    }
}
