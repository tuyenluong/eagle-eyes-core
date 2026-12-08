using System.Net;
using System.Net.Sockets;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using EagleEyes.Service.Events;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Server;

namespace EagleEyes.Service.Tests;

/// <summary>
/// The adapter against a real MQTT broker running in this process: it subscribes, and after the
/// broker is stopped and started again it has its subscription back and keeps delivering.
/// </summary>
/// <remarks>
/// The broker here is plaintext on loopback and has no accounts, which is why the options below say
/// so out loud. TLS and a per-service account are proven separately, against Mosquitto; this test
/// exists to drive the reconnect loop, which is the part that is easy to get silently wrong.
/// </remarks>
public sealed class EventBusReconnectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static MqttServer BrokerOn(int port) =>
        new MqttServerFactory().CreateMqttServer(
            new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port).Build());

    private static async Task PublishAsync(int port, AiEvent aiEvent)
    {
        using var client = new MqttClientFactory().CreateMqttClient();
        await client.ConnectAsync(
            new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).WithClientId("test-publisher").Build(),
            Ct);
        await client.PublishAsync(
            new MqttApplicationMessageBuilder()
                .WithTopic($"eagleeyes/events/{aiEvent.CameraId}")
                .WithPayload(JsonFormatter.Default.Format(aiEvent))
                .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(),
            Ct);
        await client.DisconnectAsync(cancellationToken: Ct);
    }

    private static AiEvent Event(string id) => new()
    {
        SchemaVersion = EventSchema.CurrentVersion,
        EventId = id,
        CameraId = "cam-1",
        ModuleIdVersion = "fake-detector@0.0.1",
        Class = "person",
        TsUtc = Timestamp.FromDateTimeOffset(new DateTimeOffset(2026, 12, 8, 4, 0, 0, TimeSpan.Zero)),
        Confidence = 0.8,
    };

    private static async Task Eventually(Func<bool> condition, int seconds, string what)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < end)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(100, Ct);
        }

        Assert.Fail($"Timed out after {seconds}s waiting for: {what}");
    }

    [Fact]
    public async Task The_subscription_comes_back_after_the_broker_restarts()
    {
        var port = FreePort();
        var broker = BrokerOn(port);
        await broker.StartAsync();

        var source = new MqttAiEventSource(
            Options.Create(new EventBusOptions
            {
                Host = "127.0.0.1",
                Port = port,
                // Plaintext, no account: an in-process test broker, never a site configuration.
                UseTls = false,
                ClientId = "eagleeyes-vms-consumer-test",
                ReconnectDelay = TimeSpan.FromMilliseconds(200),
            }),
            new EventCounters(),
            NullLogger<MqttAiEventSource>.Instance);

        var received = new List<string>();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var reader = Task.Run(
            async () =>
            {
                await foreach (var e in source.ReadEventsAsync(stop.Token))
                {
                    lock (received)
                    {
                        received.Add(e.EventId);
                    }
                }
            },
            CancellationToken.None);

        try
        {
            await Eventually(() => source.SubscribeCount >= 1, 10, "the first subscription");
            await PublishAsync(port, Event("before-restart"));
            await Eventually(() => received.Contains("before-restart"), 10, "the event published before the restart");

            // The broker goes away and comes back on the same port, which is what a patched box does.
            await broker.StopAsync();
            broker.Dispose();
            await Task.Delay(300, Ct);
            broker = BrokerOn(port);
            await broker.StartAsync();

            // A new MQTT session starts with no subscriptions, so this is the assertion that
            // matters: the adapter subscribed again, it did not just reconnect.
            await Eventually(() => source.SubscribeCount >= 2, 20, "the subscription to be made again");
            await PublishAsync(port, Event("after-restart"));
            await Eventually(() => received.Contains("after-restart"), 20, "an event published after the restart");
        }
        finally
        {
            await stop.CancelAsync();
            try
            {
                await reader.WaitAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
            {
            }

            await broker.StopAsync();
            broker.Dispose();
        }
    }
}
