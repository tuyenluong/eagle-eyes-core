using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Clips;

/// <summary>Reads and writes the rows extraction needs.</summary>
public interface IClipEventStore
{
    /// <summary>The segment rows of one camera.</summary>
    Task<IReadOnlyList<ClipSegment>> LoadSegmentsAsync(string cameraId, CancellationToken cancellationToken);

    /// <summary>The clip reference of an event, or null when it is empty. Also null when the event is gone.</summary>
    Task<string?> GetClipRefAsync(long eventRowId, CancellationToken cancellationToken);

    /// <summary>Sets clip reference only when it is still empty.</summary>
    /// <returns>True when the row was changed.</returns>
    Task<bool> SetClipRefIfEmptyAsync(long eventRowId, string clipRef, CancellationToken cancellationToken);
}

/// <summary>Cuts the clip and snapshot of a plan into files.</summary>
public interface IClipMaker
{
    /// <summary>Writes the clip to <paramref name="clipPath"/> and the snapshot at the event time to <paramref name="snapshotPath"/>.</summary>
    Task MakeAsync(ClipPlanResult plan, DateTimeOffset eventTime, string clipPath, string snapshotPath, CancellationToken cancellationToken);
}

/// <summary>The database implementation of <see cref="IClipEventStore"/>.</summary>
public sealed class DbClipEventStore(DbContextOptions<EagleEyesDbContext> options) : IClipEventStore
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<ClipSegment>> LoadSegmentsAsync(string cameraId, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var rows = await db.RecordingSegments.AsNoTracking().Where(s => s.CameraId == cameraId)
            .Select(s => new { s.Path, s.StartedAt, s.EndedAt }).ToListAsync(cancellationToken).ConfigureAwait(false);
        return rows.Select(r => new ClipSegment(r.Path, r.StartedAt, r.EndedAt)).ToList();
    }

    /// <inheritdoc />
    public async Task<string?> GetClipRefAsync(long eventRowId, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var value = await db.Events.AsNoTracking().Where(e => e.Id == eventRowId).Select(e => e.ClipRef).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <inheritdoc />
    public async Task<bool> SetClipRefIfEmptyAsync(long eventRowId, string clipRef, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var changed = await db.Events.Where(e => e.Id == eventRowId && (e.ClipRef == null || e.ClipRef == ""))
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.ClipRef, clipRef), cancellationToken).ConfigureAwait(false);
        return changed > 0;
    }
}

/// <summary>The ffmpeg implementation of <see cref="IClipMaker"/>.</summary>
public sealed class FfmpegClipMaker(FfmpegClipCutter cutter, SegmentLeases? leases = null) : IClipMaker
{
    /// <inheritdoc />
    public async Task MakeAsync(ClipPlanResult plan, DateTimeOffset eventTime, string clipPath, string snapshotPath, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var entries = plan.Entries ?? throw new ArgumentException("The plan has no files.", nameof(plan));

        // Constraint: retention must not delete a segment while this cut reads it, so the files stay leased until the snapshot is written too.
        using var lease = leases?.Acquire(entries.Select(e => e.Path));
        await cutter.CutAsync(entries, clipPath, cancellationToken).ConfigureAwait(false);

        var at = entries.FirstOrDefault(e => eventTime >= e.StartedAt + e.In && eventTime <= e.StartedAt + e.Out) ?? entries[0];
        var offset = eventTime - at.StartedAt;
        if (offset < at.In) offset = at.In;
        if (offset > at.Out) offset = at.Out;
        await cutter.ExtractSnapshotAsync(at.Path, offset, snapshotPath, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Takes requests off the queue and extracts each event's clip and snapshot into the object store.</summary>
public sealed class ClipExtractionWorker(
    ClipExtractionQueue queue,
    IClipEventStore events,
    IClipMaker maker,
    IObjectStore store,
    IOptions<ClipExtractionOptions> options,
    TimeProvider time,
    ILogger<ClipExtractionWorker> logger) : BackgroundService
{
    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try
        {
            await foreach (var request in queue.Reader.ReadAllAsync(stoppingToken).ConfigureAwait(false))
            {
                await ProcessAsync(request, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Extracts one request, retrying transient failures by the retry rule.</summary>
    /// <param name="request">The request.</param>
    /// <param name="cancellationToken">Cancels the work.</param>
    /// <returns>True when clip reference was set by this call.</returns>
    public async Task<bool> ProcessAsync(ClipExtractionRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var o = options.Value;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await TryOnceAsync(request, o, cancellationToken).ConfigureAwait(false);
            }
            catch (PermanentRefusalException refusal)
            {
                _ = ClipRetryPolicy.AfterPlannerRefusal(refusal.Reason);
                logger.LogWarning("No clip for event {EventId} of camera {CameraId}: {Reason}.", request.EventRowId, request.CameraId, refusal.Reason);
                return false;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (ClipRetryPolicy.AfterTransientFailure(attempt, o.MaxAttempts) == ClipRetryDecision.GiveUpExhausted)
                {
                    logger.LogError(ex, "Clip extraction for event {EventId} of camera {CameraId} failed after {Attempts} attempts; clip reference stays empty.", request.EventRowId, request.CameraId, attempt);
                    return false;
                }

                await Task.Delay(TimeSpan.FromSeconds(o.RetryDelaySeconds), time, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> TryOnceAsync(ClipExtractionRequest request, ClipExtractionOptions o, CancellationToken ct)
    {
        // Never overwrite a clip reference that is already set.
        if (await events.GetClipRefAsync(request.EventRowId, ct).ConfigureAwait(false) is not null) return false;

        var segments = await events.LoadSegmentsAsync(request.CameraId, ct).ConfigureAwait(false);
        var plan = ClipPlanner.Plan(segments, request.EventTime, TimeSpan.FromSeconds(o.PreSeconds), TimeSpan.FromSeconds(o.PostSeconds), File.Exists);
        if (!plan.IsAvailable) throw new PermanentRefusalException(plan.Reason!.Value);

        var temp = Path.Combine(Path.GetTempPath(), "eagleeyes-clip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            var clipPath = Path.Combine(temp, "clip.mp4");
            var snapshotPath = Path.Combine(temp, "snapshot.jpg");
            await maker.MakeAsync(plan, request.EventTime, clipPath, snapshotPath, ct).ConfigureAwait(false);

            var prefix = $"{request.CameraId}/{request.EventRowId}/";
            await using (var snapshot = File.OpenRead(snapshotPath))
            {
                await store.PutAsync(prefix + "snapshot.jpg", snapshot, "image/jpeg", ct).ConfigureAwait(false);
            }

            string clipKey;
            await using (var clip = File.OpenRead(clipPath))
            {
                clipKey = await store.PutAsync(prefix + "clip.mp4", clip, "video/mp4", ct).ConfigureAwait(false);
            }

            return await events.SetClipRefIfEmptyAsync(request.EventRowId, clipKey, ct).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch (IOException) { }
        }
    }

    private sealed class PermanentRefusalException(ClipUnavailableReason reason) : Exception
    {
        public ClipUnavailableReason Reason { get; } = reason;
    }
}
