using EagleEyes.Contracts.V1;
using Google.Protobuf;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;

namespace EagleEyes.Service.Events;

/// <summary>
/// Puts an event that arrived over the HTTPS webhook (S9w) onto the MQTT bus, on the topic and in the
/// payload form an AI server would have used (S9), so every other bus subscriber sees it as if it
/// had come over MQTT.
/// </summary>
/// <remarks>
/// <para>
/// Best effort by design. The caller has already committed the row, so a failure here is logged and
/// counted and never changes the answer to the AI. Proposal: the bus copy can be lost when the broker
/// is down; the card does not say whether the webhook must retry the publish.
/// </para>
/// <para>
/// Loop: when this service's own consumer is enabled it receives the republish and offers it to
/// <see cref="EventIngestor"/>, where the event_id is already stored, so the outcome is
/// <see cref="EventOutcome.DuplicateIgnored"/>. One extra read, no new row, no republish (only the
/// webhook calls this class).
/// </para>
/// </remarks>
public sealed class WebhookRepublisher : IAsyncDisposable
{
    private static readonly JsonFormatter Formatter = new(JsonFormatter.Settings.Default.WithPreserveProtoFieldNames(true));

    // Proposal: a bound on how long a webhook answer may wait for the broker.
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(3);

    private readonly EventBusOptions _options;
    private readonly ILogger<WebhookRepublisher> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IMqttClient? _client;

    /// <summary>Creates the republisher.</summary>
    /// <param name="options">Broker address, credentials, topic layout and QoS.</param>
    /// <param name="logger">Log.</param>
    public WebhookRepublisher(IOptions<EventBusOptions> options, ILogger<WebhookRepublisher> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>The topic the event goes to: the filter's prefix plus the camera id.</summary>
    /// <param name="aiEvent">The event.</param>
    /// <returns>The topic.</returns>
    public string TopicFor(AiEvent aiEvent)
    {
        ArgumentNullException.ThrowIfNull(aiEvent);
        var filter = _options.TopicFilter;
        var prefix = filter.EndsWith("/+", StringComparison.Ordinal) ? filter[..^2] : new EventBusOptions().TopicFilter[..^2];
        return $"{prefix}/{aiEvent.CameraId}";
    }

    /// <summary>Publishes the event. Never throws for a broker problem.</summary>
    /// <param name="aiEvent">The stored event.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>True when the broker accepted the message.</returns>
    public async Task<bool> TryPublishAsync(AiEvent aiEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(aiEvent);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PublishTimeout);
        try
        {
            await _gate.WaitAsync(timeout.Token);
            try
            {
                if (_client is not { IsConnected: true })
                {
                    _client?.Dispose();
                    _client = new MqttClientFactory().CreateMqttClient();
                    await _client.ConnectAsync(BuildClientOptions(), timeout.Token);
                }

                var message = new MqttApplicationMessageBuilder()
                    .WithTopic(TopicFor(aiEvent))
                    .WithPayload(System.Text.Encoding.UTF8.GetBytes(Formatter.Format(aiEvent)))
                    .WithQualityOfServiceLevel((MqttQualityOfServiceLevel)_options.QualityOfService)
                    .Build();
                var result = await _client.PublishAsync(message, timeout.Token);
                if (result.IsSuccess)
                {
                    return true;
                }

                _logger.LogWarning("Broker did not accept the republish of event {EventId}: {Reason}.", aiEvent.EventId, result.ReasonCode);
                return false;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not republish stored webhook event {EventId} to the bus; the event is stored and the AI was answered 2xx.", aiEvent.EventId);
            return false;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _client?.Dispose();
        _gate.Dispose();
        return ValueTask.CompletedTask;
    }

    private MqttClientOptions BuildClientOptions()
    {
        // A client id of its own: reusing the consumer's would make the broker drop the consumer.
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(_options.Host, _options.Port)
            .WithClientId(_options.ClientId + "-webhook")
            .WithCleanSession();
        if (!string.IsNullOrWhiteSpace(_options.Username))
        {
            builder = builder.WithCredentials(_options.Username, _options.Password);
        }

        if (_options.UseTls)
        {
            builder = builder.WithTlsOptions(t =>
            {
                t.UseTls();
                if (!string.IsNullOrWhiteSpace(_options.CaFile))
                {
                    var ca = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(_options.CaFile);
                    t.WithTrustChain(new System.Security.Cryptography.X509Certificates.X509Certificate2Collection(ca));
                }
            });
        }

        return builder.Build();
    }
}
