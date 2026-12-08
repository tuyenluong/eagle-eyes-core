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
await client.ConnectAsync(builder.Build());
var delay = burst || opts.RatePerSecond <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(1 / opts.RatePerSecond);
var sent = 0;
foreach (var o in gen.Run(scenario))
{
    await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(o.Topic).WithPayload(o.Payload)
        .WithQualityOfServiceLevel(MQTTnet.Protocol.MqttQualityOfServiceLevel.AtLeastOnce).Build());
    sent++;
    if (delay > TimeSpan.Zero) await Task.Delay(delay);
}
await client.DisconnectAsync();
Console.WriteLine($"published {sent} messages, scenario '{scenario.Name}'");
return 0;
