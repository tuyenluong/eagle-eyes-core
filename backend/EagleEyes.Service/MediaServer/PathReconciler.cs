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

/// <summary>
/// Runs <see cref="PathReconciler"/> at startup and then periodically, so a MediaMTX restart or a late start heals
/// itself. With a camera source that signals changes, a committed add or remove also runs a pass at once instead
/// of waiting for the next tick. Passes run one at a time on this loop; signals during a pass collapse into one.
/// </summary>
public sealed class MediaServerReconcileService(
    PathReconciler reconciler,
    Microsoft.Extensions.Options.IOptions<MediaServerOptions> options,
    ILogger<MediaServerReconcileService> logger,
    ICameraChangeNotifier? changes = null) : BackgroundService
{
    // Capacity one and drop-on-full: a pending signal already means "reconcile once more".
    private readonly System.Threading.Channels.Channel<bool> _changed = System.Threading.Channels.Channel.CreateBounded<bool>(
        new System.Threading.Channels.BoundedChannelOptions(1) { FullMode = System.Threading.Channels.BoundedChannelFullMode.DropWrite });
    private int _passes;

    /// <summary>Number of reconcile passes attempted. For tests.</summary>
    internal int Passes => Volatile.Read(ref _passes);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.ReconcileEnabled)
        {
            logger.LogInformation("MediaServer reconcile loop is disabled.");
            return;
        }
        if (changes is not null) changes.Changed += OnCamerasChanged;
        try
        {
            Task<bool>? signal = null;
            while (true)
            {
                try
                {
                    await reconciler.ReconcileAsync(stoppingToken);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("MediaMTX reconcile failed, will retry in {Interval}: {Message}", options.Value.ReconcileInterval, ex.Message);
                }
                Interlocked.Increment(ref _passes);

                // Reused across ticks: a wait on the channel stays pending until a change arrives.
                signal ??= _changed.Reader.WaitToReadAsync(stoppingToken).AsTask();
                var woke = await WaitAsync(signal, stoppingToken);
                if (woke is null) return;
                if (woke == WakeReason.Signal)
                {
                    _changed.Reader.TryRead(out _);
                    signal = null;
                }
            }
        }
        finally
        {
            if (changes is not null) changes.Changed -= OnCamerasChanged;
        }
    }

    private enum WakeReason { Tick, Signal }

    private void OnCamerasChanged(object? sender, EventArgs e) => _changed.Writer.TryWrite(true);

    private async Task<WakeReason?> WaitAsync(Task<bool> signal, CancellationToken token)
    {
        try
        {
            var tick = Task.Delay(options.Value.ReconcileInterval, token);
            var first = await Task.WhenAny(tick, signal);
            await first; // surfaces cancellation
            return first == signal ? WakeReason.Signal : WakeReason.Tick;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }
}
