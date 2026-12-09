using System.Globalization;
using EagleEyes.Data;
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

    private static async Task<IResult> HandleAsync(
        string cameraId,
        string? at,
        HttpContext http,
        DbContextOptions<EagleEyesDbContext> dbOptions,
        IOptions<RecordingOptionsRoot> root,
        ILoggerFactory loggers,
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
        try
        {
            await using var db = new EagleEyesDbContext(dbOptions);
            if (!await db.Cameras.AsNoTracking().AnyAsync(c => c.CameraId == cameraId, cancellationToken).ConfigureAwait(false))
            {
                return NotAvailable("unknown-camera");
            }

            // [start, end): a segment still being written has no end and is not served.
            segment = await db.RecordingSegments.AsNoTracking()
                .Where(s => s.CameraId == cameraId && s.EndedAt != null && s.StartedAt <= instant && s.EndedAt > instant)
                .OrderByDescending(s => s.StartedAt)
                .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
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
