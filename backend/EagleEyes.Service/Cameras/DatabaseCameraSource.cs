using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.EntityFrameworkCore;

namespace EagleEyes.Service.Cameras;

/// <summary>
/// Cameras in the cameras and camera_streams tables. Id maps to camera_id, DisplayName to name, StreamPath to
/// cameras.stream_path, SourceUrl to the rtsp_url of the Main stream row. Removed cameras are not listed.
/// </summary>
public sealed class DatabaseCameraSource(DbContextOptions<EagleEyesDbContext> options, ILogger<DatabaseCameraSource>? logger = null)
    : ICameraSource, ICameraStore, ICameraChangeNotifier
{
    /// <inheritdoc />
    public event EventHandler? Changed;

    /// <summary>Site that owns cameras added over gRPC; the schema requires a site and there is no site API yet.</summary>
    public const string DefaultSiteId = "default";

    /// <inheritdoc />
    public async Task<IReadOnlyList<CameraInfo>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var rows = await db.Cameras.AsNoTracking()
            .Where(c => c.RemovedAt == null)
            .Include(c => c.Streams)
            .Include(c => c.Site)
            .OrderBy(c => c.CameraId)
            .ToListAsync(cancellationToken);
        return rows.Select(c =>
        {
            var main = c.Streams.FirstOrDefault(s => s.Kind == StreamKind.Main);
            return new CameraInfo(c.CameraId, c.Name, c.StreamPath ?? c.CameraId, c.Enabled,
                main is not null && Uri.TryCreate(main.RtspUrl, UriKind.Absolute, out var u) ? u : null,
                Mode: RecordingModes.Effective(c.RecordingModeOverride, c.Site?.RecordingMode),
                ModeOverride: c.RecordingModeOverride);
        }).ToList();
    }

    /// <inheritdoc />
    public async Task<CameraWriteResult> AddAsync(CameraInfo camera, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        if (await db.Cameras.AnyAsync(c => c.CameraId == camera.Id || c.StreamPath == camera.StreamPath, cancellationToken))
        {
            return CameraWriteResult.Duplicate;
        }

        var now = DateTimeOffset.UtcNow;
        if (!await db.Sites.AnyAsync(s => s.SiteId == DefaultSiteId, cancellationToken))
        {
            db.Sites.Add(new Site { SiteId = DefaultSiteId, Name = "Default", CreatedAt = now });
        }

        var row = new Data.Camera
        {
            CameraId = camera.Id,
            SiteId = DefaultSiteId,
            Name = camera.DisplayName,
            StreamPath = camera.StreamPath,
            Enabled = camera.Enabled,
            CreatedAt = now,
        };
        if (camera.SourceUrl is not null)
        {
            row.Streams.Add(new CameraStream { Kind = StreamKind.Main, RtspUrl = camera.SourceUrl.ToString() });
        }

        db.Cameras.Add(row);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Lost a race with a concurrent add of the same id or path (unique index), or the default site.
            return CameraWriteResult.Duplicate;
        }

        RaiseChanged();
        return CameraWriteResult.Ok;
    }

    /// <inheritdoc />
    public async Task<CameraWriteResult> RemoveAsync(string id, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var row = await db.Cameras.FirstOrDefaultAsync(c => c.CameraId == id && c.RemovedAt == null, cancellationToken);
        if (row is null)
        {
            return CameraWriteResult.NotFound;
        }

        var referenced =
            await db.RecordingSegments.AnyAsync(x => x.CameraId == id, cancellationToken) ||
            await db.RecordingGaps.AnyAsync(x => x.CameraId == id, cancellationToken) ||
            await db.Events.AnyAsync(x => x.CameraId == id, cancellationToken);
        if (referenced)
        {
            row.RemovedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            db.Cameras.Remove(row);
        }

        await db.SaveChangesAsync(cancellationToken);
        RaiseChanged();
        return CameraWriteResult.Ok;
    }

    /// <inheritdoc />
    public async Task<CameraWriteResult> SetModeOverrideAsync(string id, RecordingMode? modeOverride, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var row = await db.Cameras.FirstOrDefaultAsync(c => c.CameraId == id && c.RemovedAt == null, cancellationToken);
        if (row is null)
        {
            return CameraWriteResult.NotFound;
        }

        row.RecordingModeOverride = modeOverride;
        await db.SaveChangesAsync(cancellationToken);
        RaiseChanged();
        return CameraWriteResult.Ok;
    }

    /// <inheritdoc />
    public async Task<CameraWriteResult> SetSiteModeAsync(string siteId, RecordingMode mode, CancellationToken cancellationToken)
    {
        await using var db = new EagleEyesDbContext(options);
        var row = await db.Sites.FirstOrDefaultAsync(s => s.SiteId == siteId, cancellationToken);
        if (row is null)
        {
            return CameraWriteResult.NotFound;
        }

        row.RecordingMode = mode;
        await db.SaveChangesAsync(cancellationToken);
        RaiseChanged();
        return CameraWriteResult.Ok;
    }

    // Raised only after the commit, so a listener that re-reads the list sees the change. A failing listener
    // must not turn a committed write into an error for the caller.
    private void RaiseChanged()
    {
        var handlers = Changed;
        if (handlers is null) return;
        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler>())
        {
            try
            {
                handler(this, EventArgs.Empty);
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "A camera change listener failed");
            }
        }
    }
}
