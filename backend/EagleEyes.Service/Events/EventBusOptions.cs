namespace EagleEyes.Service.Events;

/// <summary>
/// Where the event bus is and how we talk to it (seam S9/S10). Part of the adapter: the topic
/// layout and the payload encoding are the provider's vocabulary and stop here.
/// </summary>
/// <remarks>
/// <para>
/// No credential lives in this file or in <c>appsettings.json</c>. <see cref="Username"/> and
/// <see cref="Password"/> are read from configuration, and the only configuration sources that
/// carry them are environment variables (<c>EventBus__Username</c>, <c>EventBus__Password</c>) and
/// <c>dotnet user-secrets</c>. A committed file that holds them is a finding, not a convenience.
/// </para>
/// </remarks>
public sealed class EventBusOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "EventBus";

    /// <summary>Broker host.</summary>
    public string Host { get; set; } = "127.0.0.1";

    /// <summary>Broker port. 8883 is MQTT over TLS; 1883 is plaintext and only for a local test broker.</summary>
    public int Port { get; set; } = 8883;

    /// <summary>TLS on, always, on a real site (provider requirement 2, D14).</summary>
    public bool UseTls { get; set; } = true;

    /// <summary>PEM file of the CA that signed the broker certificate. Empty means the OS trust store.</summary>
    public string CaFile { get; set; } = "";

    /// <summary>Our client id on the bus. One account per service, so one client id per service.</summary>
    public string ClientId { get; set; } = "eagleeyes-vms-consumer";

    /// <summary>
    /// Topic filter. The working proposal in the Event Bus note is
    /// <c>eagleeyes/events/{camera_id}</c>, so one wildcard level subscribes to every camera.
    /// </summary>
    public string TopicFilter { get; set; } = "eagleeyes/events/+";

    /// <summary>QoS. 1 (at-least-once) is what the publisher sends and what D6 assumes.</summary>
    public int QualityOfService { get; set; } = 1;

    /// <summary>How long to wait before retrying a broken connection.</summary>
    public TimeSpan ReconnectDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How many parsed events may wait for the database before the MQTT handler blocks. Blocking the
    /// handler is the backpressure: QoS 1 is only acknowledged once we have taken the message, so a
    /// slow database slows the broker down instead of filling our memory.
    /// </summary>
    public int QueueCapacity { get; set; } = 1000;

    /// <summary>Set the consumer running. Off by default so a build with no broker still starts.</summary>
    public bool Enabled { get; set; }

    /// <summary>Path of the SQLite database file. Opened only through <c>EagleEyesDb.Options</c>.</summary>
    public string DatabasePath { get; set; } = "vms.db";

    /// <summary>Broker account name. From the environment or user-secrets, never from a committed file.</summary>
    public string Username { get; set; } = "";

    /// <summary>Broker password. From the environment or user-secrets, never from a committed file.</summary>
    public string Password { get; set; } = "";

    /// <summary>How often the counters are written to the log, so a quiet failure cannot stay quiet.</summary>
    public TimeSpan CounterReportInterval { get; set; } = TimeSpan.FromMinutes(1);
}
