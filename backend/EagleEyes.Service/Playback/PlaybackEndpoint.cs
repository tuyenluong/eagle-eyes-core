using System.Globalization;
using EagleEyes.Core;
using EagleEyes.Core.Nvr;
using EagleEyes.Data;
using EagleEyes.Service.Playback.Routing;
using EagleEyes.Service.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace EagleEyes.Service.Playback;

/// <summary>
/// <c>GET /playback/{cameraId}?at=&lt;ISO-8601 UTC&gt;</c>: serves the recorded segment that covers an instant,
/// over plain HTTP/1.1 with range support, so an ordinary player can read and seek it.
/// </summary>
public static class PlaybackEndpoint
{
    /// <summary>Response header with the segment's UTC start, ISO-8601 round-trip format.</summary>
    public const string StartHeader = "X-Segment-Start";

    /// <summary>Response header with the segment's UTC end, ISO-8601 round-trip format.</summary>
    public const string EndHeader = "X-Segment-End";

    /// <summary>The content type of the recorded MPEG-TS segments.</summary>
    public const string ContentType = "video/mp2t";

    /// <summary>Maps the route.</summary>
    /// <param name="app">The route builder.</param>
    /// <returns>The builder, for chaining.</returns>
    public static IEndpointRouteBuilder MapPlayback(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapGet("/playback/{cameraId}", HandleAsync);
        return app;
    }

    private static IResult NotAvailable(string reason) =>
        Results.Json(new { status = "not-available", reason }, statusCode: StatusCodes.Status404NotFound);

    /// <summary>Content type of NVR windows, which the adapter yields as fMP4.</summary>
    public const string NvrContentType = "video/mp4";

    // PROPOSAL: the request is a point in time, so an NVR window is fetched from the instant for at most this long.
    private static readonly TimeSpan NvrWindow = TimeSpan.FromSeconds(60);

    private static IResult Unavailable(string reason) =>
        Results.Json(new { status = "unavailable", reason }, statusCode: StatusCodes.Status503ServiceUnavailable);

    private static async Task<IResult> ServeFromNvrAsync(
        string cameraId, RecordingMode mode, DateTimeOffset instant, IReadOnlyList<IndexedSegment> segments,
        NvrPlayback nvr, HttpContext http, ILogger logger, CancellationToken cancellationToken)
    {
        if (nvr.Adapter is null || nvr.Cache is null)
        {
            logger.LogWarning("Playback: camera {Camera} is in {Mode} mode but no NVR adapter is registered", cameraId, mode);
            return Unavailable("nvr-not-configured");
        }

        try
        {
            // PROPOSAL: the NVR channel id is the camera id until a channel mapping exists.
            var channel = new NvrChannelId(cameraId);
            var request = new NvrTimeRange(instant, instant + NvrWindow);
            var recordings = await nvr.Adapter.FindRecordingsAsync(channel, request, cancellationToken).ConfigureAwait(false);
            var pieces = PlaybackRouter.Resolve(mode, request, segments, recordings);
            if (pieces[0].Kind != PlaybackSourceKind.Nvr)
            {
                return NotAvailable("no-footage");
            }

            var window = await nvr.Cache.GetOrFetchAsync(channel, pieces[0].Range, cancellationToken).ConfigureAwait(false);
            http.Response.Headers[StartHeader] = window.Range.From.ToString("O", CultureInfo.InvariantCulture);
            http.Response.Headers[EndHeader] = window.Range.To.ToString("O", CultureInfo.InvariantCulture);
            return Results.File(window.Path, NvrContentType, enableRangeProcessing: true);
        }
        catch (NvrWindowUnavailableException)
        {
            return NotAvailable("no-footage");
        }
        catch (NvrChannelNotFoundException)
        {
            return NotAvailable("nvr-channel-unknown");
        }
        catch (NvrWindowTooLargeException)
        {
            return Unavailable("nvr-window-too-large");
        }
        catch (NotSupportedException)
        {
            return Unavailable("nvr-not-supported");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Playback: NVR fetch failed for camera {Camera}", cameraId);
            return Unavailable("nvr-fetch-failed");
        }
    }

    private static async Task<IResult> HandleAsync(
        string cameraId,
        string? at,
        HttpContext http,
        DbContextOptions<EagleEyesDbContext> dbOptions,
        IOptions<RecordingOptionsRoot> root,
        ILoggerFactory loggers,
        NvrPlayback nvr,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(at))
        {
            return Results.Json(new { status = "bad-request", reason = "missing-at" }, statusCode: StatusCodes.Status400BadRequest);
        }

        if (!DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant))
        {
            return Results.Json(new { status = "bad-request", reason = "invalid-at" }, statusCode: StatusCodes.Status400BadRequest);
        }

        instant = instant.ToUniversalTime();
        var logger = loggers.CreateLogger("EagleEyes.Service.Playback");

        RecordingSegment? segment;
        RecordingMode mode;
        try
        {
            await using var db = new EagleEyesDbContext(dbOptions);
            var cam = await db.Cameras.AsNoTracking().Where(c => c.CameraId == cameraId)
                .Select(c => new { c.RecordingModeOverride, SiteMode = c.Site == null ? (RecordingMode?)null : c.Site.RecordingMode })
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (cam is null)
            {
                return NotAvailable("unknown-camera");
            }

            mode = RecordingModes.Effective(cam.RecordingModeOverride, cam.SiteMode);

            // [start, end): a segment still being written has no end and is not served.
            segment = mode == RecordingMode.NVR ? null : await SegmentIndex.Covering(db, cameraId, instant)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

            if (segment is null && mode != RecordingMode.VMS)
            {
                // Hybrid with no segment of ours at this instant, or NVR: the NVR serves it.
                var ahead = await SegmentIndex.Overlapping(db, cameraId, instant, instant + NvrWindow)
                    .Select(s => new IndexedSegment(s.Path, s.StartedAt, s.EndedAt!.Value)).ToListAsync(cancellationToken).ConfigureAwait(false);
                return await ServeFromNvrAsync(cameraId, mode, instant, ahead, nvr, http, logger, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Playback lookup failed for camera {Camera}", cameraId);
            return NotAvailable("no-footage");
        }

        if (segment is null || !RetentionPlanner.IsUnder(segment.Path, root.Value.OutputRoot))
        {
            return NotAvailable("no-footage");
        }

        var path = Path.GetFullPath(segment.Path);
        if (!File.Exists(path))
        {
            logger.LogWarning("Playback: camera {Camera} segment file {File} is indexed but missing", cameraId, Path.GetFileName(path));
            return NotAvailable("file-missing");
        }

        http.Response.Headers[StartHeader] = segment.StartedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        http.Response.Headers[EndHeader] = segment.EndedAt!.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        return Results.File(path, ContentType, enableRangeProcessing: true);
    }
}
