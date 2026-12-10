using System.Security.Cryptography;
using System.Text;

namespace EagleEyes.Service.Events;

/// <summary>
/// Transport and credential gate for <c>POST /events/webhook</c>.
/// PROPOSAL: the owner has not chosen the credential type. This is a shared bearer key per AI server
/// (<c>Authorization: Bearer key</c>); mTLS is the alternative. The config holds only the SHA-256 (hex) of each
/// key under <c>EventWebhook:Servers:serverId:KeyHash</c>. The plain key is never in a repo file: the AI
/// server and the operator take it from user-secrets or an environment variable, and put only its hash in config.
/// </summary>
public static class WebhookAuth
{
    /// <summary>A refusal to send back.</summary>
    /// <param name="Status">HTTP status.</param>
    /// <param name="Result">Short machine-readable name.</param>
    /// <param name="Detail">Human text.</param>
    public readonly record struct Refusal(int Status, string Result, string Detail);

    /// <summary>Hex SHA-256 of a key, the form kept in configuration.</summary>
    /// <param name="key">The plain key.</param>
    /// <returns>Lowercase hex of the hash.</returns>
    public static string HashKey(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));

    /// <summary>Checks transport, then credential. Null means the request may proceed.</summary>
    /// <param name="request">The request.</param>
    /// <param name="section">The <c>EventWebhook</c> section.</param>
    /// <param name="counters">Where a refusal is counted.</param>
    /// <returns>The refusal, or null.</returns>
    public static Refusal? Check(HttpRequest request, IConfigurationSection section, EventCounters counters)
    {
        // PROPOSAL: 403 for plain HTTP. AllowInsecureHttp is for tests and local development only.
        if (!request.IsHttps && !section.GetValue<bool>("AllowInsecureHttp"))
        {
            counters.RecordInsecureRefused();
            return new Refusal(StatusCodes.Status403Forbidden, "tls-required", "this endpoint accepts HTTPS only");
        }

        var hashes = section.GetSection("Servers").GetChildren()
            .Select(s => s["KeyHash"])
            .Where(h => !string.IsNullOrWhiteSpace(h))
            .Select(h => TryHex(h!))
            .Where(h => h is { Length: 32 })
            .ToList();

        var header = request.Headers.Authorization.ToString();
        const string prefix = "Bearer ";
        var matched = false;
        if (header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && header.Length > prefix.Length)
        {
            var presented = SHA256.HashData(Encoding.UTF8.GetBytes(header[prefix.Length..].Trim()));
            // No early exit: every configured hash is compared, so timing does not reveal which server matched.
            foreach (var h in hashes)
            {
                matched |= CryptographicOperations.FixedTimeEquals(presented, h!);
            }
        }

        // Zero configured servers: hashes is empty, nothing matches, everything is refused (fail closed).
        if (!matched)
        {
            counters.RecordUnauthenticated();
            return new Refusal(StatusCodes.Status401Unauthorized, "unauthenticated", "missing or wrong credential");
        }

        return null;
    }

    private static byte[]? TryHex(string s)
    {
        try { return Convert.FromHexString(s.Trim()); }
        catch (FormatException) { return null; }
    }
}
