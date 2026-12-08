using System.Text.Json;
using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

namespace FakeAiPublisher;

/// <summary>What the consumer is expected to make of a payload, judged by our own validator.</summary>
public enum Expectation { Valid, Invalid, Unparseable }

/// <summary>One MQTT message to send, with the verdict we expect.</summary>
public sealed record Outgoing(string Topic, byte[] Payload, Expectation Expected, string Mutation);

public sealed record PublisherOptions
{
    public IReadOnlyList<string> Cameras { get; init; } = ["cam-1"];
    public IReadOnlyList<string> Classes { get; init; } = ["person"];
    public string ModuleIdVersion { get; init; } = "fake-detector@0.0.1";
    public double RatePerSecond { get; init; } = 5;
    public bool Burst { get; init; }
    public int Seed { get; init; } = 1;
    public string TopicPrefix { get; init; } = "eagleeyes/events";
}

public sealed record ScenarioStep(string Mutation, int Count);

public sealed record Scenario(string Name, string Description, bool Burst, IReadOnlyList<ScenarioStep> Steps)
{
    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "scenarios");

    public static IReadOnlyList<string> Names(string? dir = null) =>
        Directory.GetFiles(dir ?? DefaultDirectory, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).Order().ToList();

    public static Scenario Load(string name, string? dir = null)
    {
        var path = Path.Combine(dir ?? DefaultDirectory, name + ".json");
        if (!File.Exists(path)) throw new FileNotFoundException($"No scenario named '{name}'. Known: {string.Join(", ", Names(dir))}");
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        var steps = root.GetProperty("steps").EnumerateArray()
            .Select(s => new ScenarioStep(s.GetProperty("mutation").GetString()!, s.GetProperty("count").GetInt32())).ToList();
        return new Scenario(name, root.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "",
            root.TryGetProperty("burst", out var b) && b.GetBoolean(), steps);
    }
}

/// <summary>Builds events. Deterministic for a given seed, so a failing test can be reproduced.</summary>
public sealed class EventGenerator(PublisherOptions options, DateTimeOffset? start = null)
{
    private readonly Random _rng = new(options.Seed);
    private long _counter;
    private AiEvent? _last;
    private readonly DateTimeOffset _clock = start ?? DateTimeOffset.UtcNow;

    public static readonly IReadOnlyList<string> Mutations =
    [
        "none", "replay", "duplicate_id_different_content", "past_timestamp", "missing_pts",
        "confidence_above_one", "confidence_negative", "missing_event_id", "bad_module_version",
        "unsupported_schema_version", "bbox_out_of_range", "missing_ts_utc", "garbage_payload",
    ];

    public AiEvent NewValid()
    {
        var n = ++_counter;
        var left = _rng.NextDouble() * 0.5;
        var top = _rng.NextDouble() * 0.5;
        var e = new AiEvent
        {
            SchemaVersion = EventSchema.CurrentVersion,
            EventId = $"fake-{options.Seed}-{n:D8}",
            CameraId = options.Cameras[_rng.Next(options.Cameras.Count)],
            ModuleIdVersion = options.ModuleIdVersion,
            Class = options.Classes[_rng.Next(options.Classes.Count)],
            TsUtc = Timestamp.FromDateTimeOffset(_clock.AddMilliseconds(n * 200)),
            Pts = Duration.FromTimeSpan(TimeSpan.FromMilliseconds(n * 200)),
            Confidence = Math.Round(0.5 + _rng.NextDouble() * 0.5, 3),
            Bbox = new BoundingBox { Left = left, Top = top, Right = left + 0.25, Bottom = top + 0.25 },
        };
        _last = e;
        return e;
    }

    public Outgoing Make(string mutation)
    {
        if (mutation == "none") return Wrap(NewValid(), Expectation.Valid, mutation);
        if (mutation == "garbage_payload")
            return new Outgoing(Topic("garbage"), "\u0000not json{{"u8.ToArray(), Expectation.Unparseable, mutation);

        if (mutation == "replay")
        {
            _last ??= NewValid();
            return Wrap(_last.Clone(), Expectation.Valid, mutation); // byte-identical, same event_id
        }

        var prev = _last?.EventId; var e = NewValid().Clone(); _prevId = prev ?? _prevId;
        var expect = Expectation.Invalid;
        switch (mutation)
        {
            case "duplicate_id_different_content":
                e.EventId = _prevId ?? e.EventId; e.Class = e.Class + "-changed"; expect = Expectation.Valid; break;
            case "past_timestamp":
                e.TsUtc = Timestamp.FromDateTimeOffset(_clock.AddHours(-6)); expect = Expectation.Valid; break;
            case "missing_pts": e.Pts = null; expect = Expectation.Valid; break;
            case "confidence_above_one": e.Confidence = 1.7; break;
            case "confidence_negative": e.Confidence = -0.2; break;
            case "missing_event_id": e.EventId = ""; break;
            case "bad_module_version": e.ModuleIdVersion = "no-version-here"; break;
            case "unsupported_schema_version": e.SchemaVersion = 99; break;
            case "bbox_out_of_range": e.Bbox = new BoundingBox { Left = 0, Top = 0, Right = 4096, Bottom = 4096 }; break;
            case "missing_ts_utc": e.TsUtc = null; break;
            default: throw new ArgumentException($"Unknown mutation '{mutation}'. Known: {string.Join(", ", Mutations)}");
        }
        return Wrap(e, expect, mutation);
    }

    private string? _prevId;

    public IEnumerable<Outgoing> Run(Scenario scenario)
    {
        foreach (var step in scenario.Steps)
            for (var i = 0; i < step.Count; i++)
            {
                var o = Make(step.Mutation);
                yield return o;
            }
    }

    private string Topic(string camera) => $"{options.TopicPrefix}/{camera}";

    private Outgoing Wrap(AiEvent e, Expectation expect, string mutation)
    {
        _prevId = e.EventId.Length > 0 ? e.EventId : _prevId;
        return new Outgoing(Topic(string.IsNullOrEmpty(e.CameraId) ? "unknown" : e.CameraId), Encode(e), expect, mutation);
    }

    /// <summary>Payload encoding: protobuf canonical JSON with the proto field names. Binary protobuf is the other candidate; see report.</summary>
    public static byte[] Encode(AiEvent e) =>
        System.Text.Encoding.UTF8.GetBytes(new JsonFormatter(JsonFormatter.Settings.Default.WithPreserveProtoFieldNames(true)).Format(e));

    public static AiEvent? TryDecode(byte[] payload)
    {
        try { return new JsonParser(JsonParser.Settings.Default).Parse<AiEvent>(System.Text.Encoding.UTF8.GetString(payload)); }
        catch (Exception) { return null; }
    }
}
