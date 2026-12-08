using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using EagleEyes.Core;

namespace EagleEyes.Service.MediaServer;

/// <summary>A path as MediaMTX has it configured.</summary>
/// <param name="Name">Path name.</param>
/// <param name="Source">Configured source as the API reports it; MediaMTX redacts any user-info to <c>&lt;redacted&gt;</c>.</param>
/// <param name="SourceOnDemand">Configured sourceOnDemand.</param>
public sealed record ConfiguredPath(string Name, string? Source, bool SourceOnDemand);

/// <summary>Result of a media server health probe.</summary>
/// <param name="Reachable">True when the REST API answered.</param>
/// <param name="Paths">Runtime state of every path; empty when unreachable.</param>
/// <param name="Error">Why it was not reachable, otherwise null.</param>
public sealed record MediaServerHealth(bool Reachable, IReadOnlyList<MediaServerPath> Paths, string? Error);

/// <summary>
/// <see cref="IMediaServerControl"/> over the MediaMTX v3 REST API, using a typed <see cref="HttpClient"/>.
/// Nothing is shelled out.
/// </summary>
public sealed class MediaMtxClient(HttpClient http) : IMediaServerControl
{
    /// <inheritdoc />
    public SeamVersion Version => new(IMediaServerControl.CurrentVersion);

    /// <inheritdoc />
    public async Task AddOrUpdatePathAsync(CameraId camera, Uri sourceUrl, bool sourceOnDemand, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sourceUrl);
        var name = Uri.EscapeDataString(camera.Value);
        var body = new JsonObject
        {
            ["source"] = sourceUrl.OriginalString,
            ["sourceOnDemand"] = sourceOnDemand,
        };

        using var existing = await http.GetAsync($"v3/config/paths/get/{name}", cancellationToken).ConfigureAwait(false);
        var verb = existing.StatusCode == HttpStatusCode.NotFound ? "add" : "replace";
        if (existing.StatusCode != HttpStatusCode.NotFound)
        {
            await EnsureOk(existing, "get path").ConfigureAwait(false);
        }

        using var response = await http.PostAsJsonAsync($"v3/config/paths/{verb}/{name}", body, cancellationToken).ConfigureAwait(false);
        await EnsureOk(response, $"{verb} path").ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task RemovePathAsync(CameraId camera, CancellationToken cancellationToken)
    {
        using var response = await http.DeleteAsync($"v3/config/paths/delete/{Uri.EscapeDataString(camera.Value)}", cancellationToken).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return; // already gone is the goal state
        }
        await EnsureOk(response, "delete path").ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<MediaServerPath>> ListPathsAsync(CancellationToken cancellationToken)
    {
        var configured = await ListConfiguredPathsAsync(cancellationToken).ConfigureAwait(false);
        var runtime = await ListRuntimeAsync(cancellationToken).ConfigureAwait(false);
        return configured
            .Select(c => new MediaServerPath(
                c.Name,
                Redact(c.Source),
                runtime.TryGetValue(c.Name, out var ready) && ready))
            .ToList();
    }

    /// <summary>Paths as configured in MediaMTX, including the default <c>all_others</c> entry. Source URLs are unredacted.</summary>
    public async Task<IReadOnlyList<ConfiguredPath>> ListConfiguredPathsAsync(CancellationToken cancellationToken)
    {
        var result = new List<ConfiguredPath>();
        for (var page = 0; ; page++)
        {
            var root = await GetJsonAsync($"v3/config/paths/list?page={page}&itemsPerPage=100", cancellationToken).ConfigureAwait(false);
            foreach (var item in root["items"]!.AsArray())
            {
                var name = item!["name"]!.GetValue<string>();
                var source = item["source"]?.GetValue<string>();
                var onDemand = item["sourceOnDemand"]?.GetValue<bool>() ?? false;
                result.Add(new ConfiguredPath(name, source, onDemand));
            }
            if (page + 1 >= root["pageCount"]!.GetValue<int>())
            {
                return result;
            }
        }
    }

    /// <summary>Probes the REST API and reads the runtime state of every path. Never throws for connectivity problems.</summary>
    public async Task<MediaServerHealth> GetHealthAsync(CancellationToken cancellationToken)
    {
        try
        {
            var paths = await ListPathsAsync(cancellationToken).ConfigureAwait(false);
            return new MediaServerHealth(true, paths, null);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException && !cancellationToken.IsCancellationRequested)
        {
            return new MediaServerHealth(false, [], ex.Message);
        }
    }

    private async Task<Dictionary<string, bool>> ListRuntimeAsync(CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, bool>(StringComparer.Ordinal);
        for (var page = 0; ; page++)
        {
            var root = await GetJsonAsync($"v3/paths/list?page={page}&itemsPerPage=100", cancellationToken).ConfigureAwait(false);
            foreach (var item in root["items"]!.AsArray())
            {
                map[item!["name"]!.GetValue<string>()] = item["ready"]?.GetValue<bool>() ?? false;
            }
            if (page + 1 >= root["pageCount"]!.GetValue<int>())
            {
                return map;
            }
        }
    }

    private async Task<JsonNode> GetJsonAsync(string relative, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync(relative, cancellationToken).ConfigureAwait(false);
        await EnsureOk(response, "GET " + relative.Split('?')[0]).ConfigureAwait(false);
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return JsonNode.Parse(text) ?? throw new InvalidOperationException("MediaMTX returned an empty JSON body.");
    }

    private static async Task EnsureOk(HttpResponseMessage response, string what)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }
        var detail = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
        throw new HttpRequestException($"MediaMTX {what} failed: {(int)response.StatusCode} {response.ReasonPhrase}: {detail}", null, response.StatusCode);
    }

    /// <summary>Drops the user-info part of an RTSP URL so credentials never leave this class through the seam.</summary>
    internal static Uri? Redact(string? source)
    {
        var stripped = StripUserInfo(source);
        return stripped is not null && Uri.TryCreate(stripped, UriKind.Absolute, out var uri)
            ? uri
            : null; // e.g. "publisher" or "redirect": not a URL we can show
    }

    /// <summary>
    /// Removes <c>user:pass@</c> from a URL string. MediaMTX itself already answers with
    /// <c>rtsp://&lt;redacted&gt;:&lt;redacted&gt;@host/...</c>, so this is also how a configured source is compared
    /// with a desired one.
    /// </summary>
    internal static string? StripUserInfo(string? url) =>
        url is null ? null : System.Text.RegularExpressions.Regex.Replace(url, @"^([a-zA-Z][a-zA-Z0-9+.-]*://)[^/@]*@", "$1");
}
