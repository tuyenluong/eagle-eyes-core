using System.Buffers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using EagleEyes.Contracts.V1;
using EagleEyes.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;

namespace EagleEyes.Service.Events;

/// <summary>
/// The AI adapter over MQTT (seam S9/S10). Subscribes to our own broker with our own account over
/// TLS, reads whatever the provider publishes, and hands up <see cref="AiEvent"/>s.
/// </summary>
/// <remarks>
/// <para>
/// This class and <see cref="AiEventPayloadCodec"/> are the only code in the service that knows the
/// provider's wire form: the topic layout, the encoding, the field names. "Their vocabulary stops
/// at the adapter."
/// </para>
/// <para>
/// Reconnect is the point of the loop below, not a nicety: the broker on an on-premise site is
/// restarted by whoever is patching the box. A fresh MQTT session starts with no subscriptions, so
/// the subscribe is inside the connect, every time.
/// </para>
/// </remarks>
public sealed class MqttAiEventSource : IAiEventSource
{
    private readonly EventBusOptions _options;
    private readonly EventCounters _counters;
    private readonly ILogger<MqttAiEventSource> _logger;

    /// <summary>Creates the adapter.</summary>
    /// <param name="options">Broker address, topic filter, QoS and credentials.</param>
    /// <param name="counters">Where unreadable payloads are counted.</param>
    /// <param name="logger">Log.</param>
    public MqttAiEventSource(
        IOptions<EventBusOptions> options,
        EventCounters counters,
        ILogger<MqttAiEventSource> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options.Value;
        _counters = counters;
        _logger = logger;
    }

    /// <inheritdoc />
    public SeamVersion Version => new(IAiEventSource.CurrentVersion);

    /// <summary>How many times this adapter has (re)connected and subscribed. Visible for the reconnect test.</summary>
    public int SubscribeCount { get; private set; }

    /// <inheritdoc />
    public async IAsyncEnumerable<AiEvent> ReadEventsAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Bounded, and the writer waits: that is the backpressure. The MQTT handler does not return
        // until the event is queued, and QoS 1 is only acknowledged when the handler returns, so a
        // database slower than the stream slows the broker rather than growing our heap.
        var channel = Channel.CreateBounded<AiEvent>(new BoundedChannelOptions(_options.QueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });

        using var client = new MqttClientFactory().CreateMqttClient();
        client.ApplicationMessageReceivedAsync += async e =>
        {
            _counters.Delivered();
            var payload = e.ApplicationMessage.Payload.ToArray();
            if (AiEventPayloadCodec.TryRead(payload, out var aiEvent, out var error))
            {
                await channel.Writer.WriteAsync(aiEvent!, cancellationToken);
                return;
            }

            _counters.Record(EventOutcome.Unparseable);
            _logger.LogWarning(
                "Unreadable payload on topic '{Topic}' ({Bytes} bytes): {Error} Payload begins: {Excerpt}. Unreadable total: {UnparseableTotal}.",
                e.ApplicationMessage.Topic,
                payload.Length,
                error,
                AiEventPayloadCodec.Excerpt(payload),
                _counters.Count(EventOutcome.Unparseable));
        };

        var connector = Task.Run(() => StayConnectedAsync(client, cancellationToken), CancellationToken.None);

        try
        {
            await foreach (var aiEvent in channel.Reader.ReadAllAsync(cancellationToken))
            {
                yield return aiEvent;
            }
        }
        finally
        {
            channel.Writer.TryComplete();
            try
            {
                await connector.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
                // Shutting down; the client is disposed either way.
            }
        }
    }

    private async Task StayConnectedAsync(IMqttClient client, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                if (!client.IsConnected)
                {
                    var result = await client.ConnectAsync(BuildClientOptions(), cancellationToken);
                    if (result.ResultCode != MqttClientConnectResultCode.Success)
                    {
                        // MQTTnet returns a code rather than throwing on a refused login. Without
                        // saying so here, a wrong account reads as "no events arrived".
                        _logger.LogError(
                            "The broker at {Host}:{Port} refused our connection: {Code} {Reason}. Check the account for '{ClientId}' and its ACL.",
                            _options.Host, _options.Port, result.ResultCode, result.ReasonString, _options.ClientId);
                        await Task.Delay(_options.ReconnectDelay, cancellationToken);
                        continue;
                    }

                    // Always after connecting: a new session has no subscriptions, so a reconnect
                    // that did not re-subscribe would look healthy and deliver nothing.
                    await client.SubscribeAsync(
                        new MqttClientSubscribeOptionsBuilder()
                            .WithTopicFilter(_options.TopicFilter, (MqttQualityOfServiceLevel)_options.QualityOfService)
                            .Build(),
                        cancellationToken);
                    SubscribeCount++;
                    _logger.LogInformation(
                        "Subscribed to '{TopicFilter}' at QoS {Qos} on {Host}:{Port} (TLS {Tls}) as '{ClientId}'. Subscription number {Count} since start.",
                        _options.TopicFilter, _options.QualityOfService, _options.Host, _options.Port,
                        _options.UseTls ? "on" : "OFF", _options.ClientId, SubscribeCount);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Not connected to the event bus at {Host}:{Port}: {Error}. Retrying in {Delay}. The broker queues meanwhile; nothing is lost unless it drops the session.",
                    _options.Host, _options.Port, ex.Message, _options.ReconnectDelay);
            }

            try
            {
                await Task.Delay(_options.ReconnectDelay, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private MqttClientOptions BuildClientOptions()
    {
        var builder = new MqttClientOptionsBuilder()
            .WithTcpServer(_options.Host, _options.Port)
            .WithClientId(_options.ClientId)
            // A clean session on purpose: we re-subscribe on every connect and dedupe on event_id,
            // so there is nothing to gain from a session the broker has to keep for us.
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
                    var ca = X509CertificateLoader.LoadCertificateFromFile(_options.CaFile);
                    t.WithTrustChain(new X509Certificate2Collection(ca));
                }
            });
        }

        return builder.Build();
    }
}
