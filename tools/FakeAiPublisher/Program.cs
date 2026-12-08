using EagleEyes.Contracts;
using FakeAiPublisher;
using MQTTnet;

// Usage: FakeAiPublisher --scenario <name> | --list
//   [--host h] [--port p] [--cameras a,b] [--classes x,y] [--rate n] [--burst] [--count n] [--seed n]
// Credentials and TLS come from the environment only: FAKEAI_MQTT_USER, FAKEAI_MQTT_PASSWORD,
// FAKEAI_MQTT_CA_FILE (CA certificate path), FAKEAI_MQTT_TLS=0 to disable TLS (local test brokers only).
var a = args.ToList();
string? Opt(string n) { var i = a.IndexOf("--" + n); return i >= 0 && i + 1 < a.Count ? a[i + 1] : null; }
bool Flag(string n) => a.Contains("--" + n);

if (Flag("list")) { foreach (var n in Scenario.Names()) Console.WriteLine($"{n}\t{Scenario.Load(n).Description}"); return 0; }

var opts = new PublisherOptions
{
    Cameras = (Opt("cameras") ?? "cam-1").Split(',', StringSplitOptions.RemoveEmptyEntries),
    Classes = (Opt("classes") ?? "person").Split(',', StringSplitOptions.RemoveEmptyEntries),
    RatePerSecond = double.Parse(Opt("rate") ?? "5", System.Globalization.CultureInfo.InvariantCulture),
    Burst = Flag("burst"),
    Seed = int.Parse(Opt("seed") ?? "1"),
};
var gen = new EventGenerator(opts);
var scenarioName = Opt("scenario");
var scenario = scenarioName is null
    ? new Scenario("adhoc", "", opts.Burst, [new ScenarioStep("none", int.Parse(Opt("count") ?? "20"))])
    : Scenario.Load(scenarioName);
var burst = opts.Burst || scenario.Burst;

var tls = Environment.GetEnvironmentVariable("FAKEAI_MQTT_TLS") != "0";
var builder = new MqttClientOptionsBuilder()
    .WithTcpServer(Opt("host") ?? "localhost", int.Parse(Opt("port") ?? (tls ? "8883" : "1883")))
    .WithClientId("fake-ai-publisher");
var user = Environment.GetEnvironmentVariable("FAKEAI_MQTT_USER");
if (user is not null) builder.WithCredentials(user, Environment.GetEnvironmentVariable("FAKEAI_MQTT_PASSWORD") ?? "");
if (tls)
{
    var ca = Environment.GetEnvironmentVariable("FAKEAI_MQTT_CA_FILE");
    builder.WithTlsOptions(t =>
    {
        t.UseTls();
        if (ca is not null)
        {
            var caCert = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadCertificateFromFile(ca);
            t.WithTrustChain(new System.Security.Cryptography.X509Certificates.X509Certificate2Collection(caCert));
        }
    });
}

using var client = new MqttClientFactory().CreateMqttClient();
try
{
    // MQTTnet does NOT throw on a refused login: it returns a result code. Without this check a wrong
    // password falls through to the first publish and reports as a publish failure, which sends
    // whoever is debugging the broker in the wrong direction. Measured on MQTTnet 5.2 and Mosquitto 2.1.4.
    var connected = await client.ConnectAsync(builder.Build());
    if (connected.ResultCode != MqttClientConnectResultCode.Success)
    {
        Console.Error.WriteLine($"broker refused the connection: {connected.ResultCode}" +
            (string.IsNullOrEmpty(connected.ReasonString) ? "" : $" ({connected.ReasonString})"));
        return 2;
    }
}
catch (Exception ex)
{
    // A wrong password, a missing CA or a plaintext port are the three failures this tool is used to
    // provoke on purpose. They must read as one line, not as a stack trace, and must exit non-zero.
    Console.Error.WriteLine($"connect to {Opt("host") ?? "localhost"}:{Opt("port") ?? (tls ? "8883" : "1883")} failed: {ex.GetType().Name}: {ex.Message}");
    return 2;
}
var pacer = new Pacer(burst ? 0 : opts.RatePerSecond);
var clock = System.Diagnostics.Stopwatch.StartNew();
var sent = 0;
try
{
    foreach (var o in gen.Run(scenario))
    {
        var wait = pacer.WaitBefore(sent, clock.Elapsed);
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
        await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(o.Topic).WithPayload(o.Payload)
            .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).Build());
        sent++;
    }
}
catch (Exception ex)
{
    // An ACL that refuses the topic lands here. Report how far it got, so a partial publish is visible.
    Console.Error.WriteLine($"publish failed after {sent} of scenario '{scenario.Name}': {ex.GetType().Name}: {ex.Message}");
    return 3;
}
await client.DisconnectAsync();
Console.WriteLine($"published {sent} messages, scenario '{scenario.Name}'");
return 0;
