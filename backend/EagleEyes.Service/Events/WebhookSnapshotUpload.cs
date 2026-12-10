using System.Security.Cryptography;
using EagleEyes.Contracts.V1;
using EagleEyes.Core;
using EagleEyes.Data;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace EagleEyes.Service.Events;

/// <summary>
/// The multipart form of <c>POST /events/webhook</c>: a part named <c>event</c> (the same JSON the plain
/// body carries) and an optional part named <c>snapshot</c> (image/jpeg or image/png).
/// PROPOSAL, not decided by the owner: the part names, the 2 MB snapshot cap, the key name and the
/// "snapshot store failure still answers 2xx" rule below.
/// </summary>
internal static class WebhookSnapshotUpload
{
    /// <summary>Multipart part holding the event JSON.</summary>
    public const string EventPart = "event";

    /// <summary>Multipart part holding the snapshot image.</summary>
    public const string SnapshotPart = "snapshot";

    /// <summary>PROPOSAL: cap on the snapshot part. Over it the answer is 413 and nothing is stored.</summary>
    public const int MaxSnapshotBytes = 2 * 1024 * 1024;

    // Headroom for boundaries and part headers on top of the two part caps.
    private const int EnvelopeBytes = 16 * 1024;

    /// <summary>What a multipart request carried, or why it was refused.</summary>
    internal sealed record Parsed(byte[]? Event, byte[]? Snapshot, string? SnapshotContentType, int Status, string? Result, string? Detail);

    /// <summary>True when the request is multipart/form-data.</summary>
    public static bool IsMultipart(HttpRequest request) =>
        request.ContentType is { } ct && ct.StartsWith("multipart/form-data", StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the parts with a cap on each. Nothing is touched in the store or the database here.</summary>
    public static async Task<Parsed> ReadAsync(HttpRequest request, int maxEventBytes, CancellationToken ct)
    {
        var bodyLimit = request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodyLimit is { IsReadOnly: false }) bodyLimit.MaxRequestBodySize = (long)maxEventBytes + MaxSnapshotBytes + EnvelopeBytes;

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            HeaderUtilities.RemoveQuotes(media.Boundary).Value is not { Length: > 0 } boundary)
        {
            return Refuse(StatusCodes.Status400BadRequest, "unparseable", "multipart body without a boundary");
        }

        byte[]? eventBytes = null, snapshot = null;
        string? snapshotType = null;
        try
        {
            var reader = new MultipartReader(boundary, request.Body) { HeadersLengthLimit = 8 * 1024 };
            while (await reader.ReadNextSectionAsync(ct) is { } section)
            {
                var name = ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var cd)
                    ? HeaderUtilities.RemoveQuotes(cd.Name).Value : null;
                switch (name)
                {
                    case EventPart when eventBytes is null:
                        eventBytes = await ReadCappedAsync(section.Body, maxEventBytes, ct);
                        if (eventBytes is null) return Refuse(StatusCodes.Status413PayloadTooLarge, "too-large", "event part exceeds the size cap");
                        break;
                    case SnapshotPart when snapshot is null:
                        snapshotType = section.ContentType?.Split(';')[0].Trim().ToLowerInvariant();
                        if (snapshotType is not ("image/jpeg" or "image/png"))
                            return Refuse(StatusCodes.Status415UnsupportedMediaType, "unsupported-snapshot", "snapshot must be image/jpeg or image/png");
                        snapshot = await ReadCappedAsync(section.Body, MaxSnapshotBytes, ct);
                        if (snapshot is null) return Refuse(StatusCodes.Status413PayloadTooLarge, "too-large", "snapshot exceeds the size cap");
                        if (!MatchesMagic(snapshot, snapshotType))
                            return Refuse(StatusCodes.Status415UnsupportedMediaType, "unsupported-snapshot", "snapshot bytes are not the declared image type");
                        break;
                    default:
                        return Refuse(StatusCodes.Status400BadRequest, "unparseable", "unexpected or repeated multipart part");
                }
            }
        }
        catch (InvalidDataException ex)
        {
            return Refuse(StatusCodes.Status400BadRequest, "unparseable", ex.Message);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Refuse(StatusCodes.Status413PayloadTooLarge, "too-large", "body exceeds the size cap");
        }

        return eventBytes is null
            ? Refuse(StatusCodes.Status400BadRequest, "unparseable", "multipart body has no 'event' part")
            : new Parsed(eventBytes, snapshot, snapshotType, 0, null, null);
    }

    /// <summary>
    /// Writes the snapshot and records it. Call only after the event row was newly committed. Returns null on
    /// success, or a short reason on failure. PROPOSAL: a failure here is logged and the answer stays 2xx,
    /// because the event row is committed and a 5xx would only make the AI resend an event that now answers
    /// "duplicate", so the snapshot would be lost either way. The reason goes in the response detail.
    /// </summary>
    public static async Task<string?> StoreAsync(
        IServiceProvider services, AiEvent aiEvent, byte[] snapshot, string contentType, ILogger logger, CancellationToken ct)
    {
        try
        {
            var store = services.GetRequiredService<IObjectStore>();
            var options = services.GetRequiredService<DbContextOptions<EagleEyesDbContext>>();
            await using var db = new EagleEyesDbContext(options);
            var siteId = await db.Cameras.AsNoTracking().Where(c => c.CameraId == aiEvent.CameraId)
                .Select(c => c.SiteId).FirstOrDefaultAsync(ct);
            if (siteId is null) return "snapshot not stored: camera not found";

            // Seam S6 key layout: site/camera/event/<object>.
            var ext = contentType == "image/png" ? "png" : "jpg";
            var key = $"{Segment(siteId)}/{Segment(aiEvent.CameraId)}/{Segment(aiEvent.EventId)}/snapshot.{ext}";
            using var content = new MemoryStream(snapshot, writable: false);
            await store.PutAsync(key, content, contentType, ct);

            db.Snapshots.Add(new Snapshot
            {
                EventId = aiEvent.EventId,
                ObjectKey = key,
                CapturedAt = aiEvent.TsUtc.ToDateTimeOffset(),
                SizeBytes = snapshot.Length,
            });
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Snapshot for event {EventId} was not stored; the event row is committed", aiEvent.EventId);
            return "snapshot not stored: see the service log";
        }
    }

    // A path segment that cannot climb out of the store or add depth. Safe characters pass through unchanged.
    private static string Segment(string value)
    {
        var s = Uri.EscapeDataString(value);
        return s is "" or "." or ".." ? "_" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)))[..8] : s;
    }

    private static bool MatchesMagic(byte[] b, string type) => type == "image/png"
        ? b.Length > 8 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47
        : b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF;

    private static async Task<byte[]?> ReadCappedAsync(Stream s, int max, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[8192];
        int n;
        while ((n = await s.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > max) return null;
            ms.Write(buffer, 0, n);
        }

        return ms.ToArray();
    }

    private static Parsed Refuse(int status, string result, string detail) => new(null, null, null, status, result, detail);
}
