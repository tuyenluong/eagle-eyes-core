using System.Buffers;
using System.Net;
using System.Net.Sockets;
using EagleEyes.Contracts;
using FakeAiPublisher;
using MQTTnet;
using MQTTnet.Server;

namespace EagleEyes.FakeAiPublisher.Tests;

public sealed class PublisherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static EventGenerator Gen() => new(new PublisherOptions { Cameras = ["cam-a", "cam-b"], Classes = ["person", "car"] });

    private static Expectation Judge(Outgoing o)
    {
        var e = EventGenerator.TryDecode(o.Payload);
        if (e is null) return Expectation.Unparseable;
        return AiEventValidator.Validate(e).IsValid ? Expectation.Valid : Expectation.Invalid;
    }

    [Fact]
    public void Valid_events_are_accepted_by_the_real_validator()
    {
        var g = Gen();
        for (var i = 0; i < 100; i++)
        {
            var o = g.Make("none");
            var e = EventGenerator.TryDecode(o.Payload)!;
            var r = AiEventValidator.Validate(e);
            Assert.True(r.IsValid, string.Join("; ", r.Errors));
        }
    }

    [Theory]
    [InlineData("confidence_above_one", "confidence")]
    [InlineData("confidence_negative", "confidence")]
    [InlineData("missing_event_id", "event_id")]
    [InlineData("bad_module_version", "module_id_version")]
    [InlineData("unsupported_schema_version", "schema_version")]
    [InlineData("bbox_out_of_range", "bbox")]
    [InlineData("missing_ts_utc", "ts_utc")]
    public void Invalid_events_are_rejected_by_the_real_validator_naming_the_field(string mutation, string field)
    {
        var o = Gen().Make(mutation);
        var r = AiEventValidator.Validate(EventGenerator.TryDecode(o.Payload));
        Assert.False(r.IsValid);
        Assert.Contains(r.Errors, x => x.Field.StartsWith(field));
    }

    [Fact]
    public void Garbage_payload_does_not_decode()
    {
        Assert.Null(EventGenerator.TryDecode(Gen().Make("garbage_payload").Payload));
    }

    [Fact]
    public void Every_scenario_file_matches_the_validators_verdict_for_every_message()
    {
        var names = Scenario.Names();
        Assert.True(names.Count >= 8);
        foreach (var name in names)
            foreach (var o in Gen().Run(Scenario.Load(name)))
                Assert.True(o.Expected == Judge(o), $"{name}/{o.Mutation}: expected {o.Expected}, validator says {Judge(o)}");
    }

    [Fact]
    public void Scenario_can_be_asked_for_by_name_and_unknown_name_fails_clearly()
    {
        Assert.Equal(4, Gen().Run(Scenario.Load("replay-same-id")).Count());
        Assert.Throws<FileNotFoundException>(() => Scenario.Load("nope"));
    }

    [Fact]
    public void Replay_scenario_repeats_the_same_event_id_with_identical_bytes()
    {
        var msgs = Gen().Run(Scenario.Load("replay-same-id")).ToList();
        Assert.All(msgs, m => Assert.Equal(msgs[0].Payload, m.Payload));
    }

    [Fact]
    public void Duplicate_id_with_different_content_shares_the_id_but_not_the_bytes()
    {
        var m = Gen().Run(Scenario.Load("duplicate-id-different-content")).ToList();
        Assert.Equal(EventGenerator.TryDecode(m[0].Payload)!.EventId, EventGenerator.TryDecode(m[1].Payload)!.EventId);
        Assert.NotEqual(m[0].Payload, m[1].Payload);
    }

    [Fact]
    public void Out_of_order_scenario_has_timestamps_going_backwards()
    {
        var ts = Gen().Run(Scenario.Load("out-of-order")).Select(o => EventGenerator.TryDecode(o.Payload)!.TsUtc.ToDateTimeOffset()).ToList();
        Assert.True(ts[3] < ts[2]);
    }

    [Fact]
    public void Missing_pts_scenario_has_no_pts_and_is_still_valid()
    {
        var o = Gen().Make("missing_pts");
        var e = EventGenerator.TryDecode(o.Payload)!;
        Assert.Null(e.Pts);
        Assert.True(AiEventValidator.Validate(e).IsValid);
    }

    [Fact]
    public void Cameras_and_classes_are_configurable_and_used()
    {
        var g = Gen();
        var ev = Enumerable.Range(0, 200).Select(_ => EventGenerator.TryDecode(g.Make("none").Payload)!).ToList();
        Assert.Equal(["cam-a", "cam-b"], ev.Select(e => e.CameraId).Distinct().Order());
        Assert.Equal(["car", "person"], ev.Select(e => e.Class).Distinct().Order());
        Assert.True(Scenario.Load("burst").Burst);
    }

    [Fact]
    public async Task Messages_reach_a_real_MQTT_broker_in_process()
    {
        int port;
        using (var l = new TcpListener(IPAddress.Loopback, 0)) { l.Start(); port = ((IPEndPoint)l.LocalEndpoint).Port; }
        var received = new List<byte[]>();
        var serverOpts = new MqttServerOptionsBuilder().WithDefaultEndpoint().WithDefaultEndpointPort(port).Build();
        using var server = new MqttServerFactory().CreateMqttServer(serverOpts);
        server.InterceptingPublishAsync += a => { lock (received) received.Add(a.ApplicationMessage.Payload.ToArray()); return Task.CompletedTask; };
        await server.StartAsync();
        try
        {
            using var client = new MqttClientFactory().CreateMqttClient();
            await client.ConnectAsync(new MqttClientOptionsBuilder().WithTcpServer("127.0.0.1", port).Build(), Ct);
            var sent = Gen().Run(Scenario.Load("malformed")).ToList();
            foreach (var o in sent)
                await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(o.Topic).WithPayload(o.Payload).WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).Build(), Ct);
            await client.DisconnectAsync(cancellationToken: Ct);
            lock (received) Assert.Equal(sent.Select(s => s.Payload), received);
        }
        finally { await server.StopAsync(); }
    }
}
