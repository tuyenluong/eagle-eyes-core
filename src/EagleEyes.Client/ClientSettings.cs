namespace EagleEyes.Client;

/// <summary>Client settings, bound from the "Client" section of appsettings.json and environment
/// variables (for example <c>Client__BackendAddress</c>).</summary>
public sealed class ClientSettings
{
    public const string SectionName = "Client";

    /// <summary>Backend gRPC address. The POC backend speaks plaintext HTTP/2.</summary>
    public string BackendAddress { get; set; } = "http://localhost:5080";

    /// <summary>Deadline for a single backend call.</summary>
    public double RequestTimeoutSeconds { get; set; } = 5;

    /// <summary>How often a healthy connection is re-checked (also refreshes the camera list).</summary>
    public double HealthPollSeconds { get; set; } = 5;

    /// <summary>First retry delay after a failure.</summary>
    public double ReconnectInitialDelaySeconds { get; set; } = 1;

    /// <summary>Upper bound of the retry delay.</summary>
    public double ReconnectMaxDelaySeconds { get; set; } = 30;

    /// <summary>Multiplier applied to the delay after each consecutive failure.</summary>
    public double ReconnectBackoffFactor { get; set; } = 2.0;

    /// <summary>Random jitter as a fraction of the delay (0.2 means plus or minus 20 percent).</summary>
    public double ReconnectJitterFraction { get; set; } = 0.2;
}
