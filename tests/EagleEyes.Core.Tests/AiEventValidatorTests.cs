using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;
using Google.Protobuf.WellKnownTypes;

namespace EagleEyes.Core.Tests;

/// <summary>
/// An event comes from a bought AI provider over MQTT, so it is untrusted input. Every test here is
/// a shape a real provider has shipped at some point, and each one has to fail with a message that
/// names the field.
/// </summary>
public class AiEventValidatorTests
{
    private static AiEvent ValidEvent() => new()
    {
        SchemaVersion = EventSchema.CurrentVersion,
        EventId = "6f1c0b22-0c6e-4f8e-9c7f-2f2f5a0c1111",
        CameraId = "cam01",
        RuleId = "loitering-gate-1",
        ModuleIdVersion = "person-detector@2.3.1",
        Class = "person",
        ZoneId = "gate-1-apron",
        TsUtc = UtcTimestamp.Parse("2026-12-08T04:05:06.123Z"),
        Pts = Duration.FromTimeSpan(TimeSpan.FromSeconds(12.5)),
        Confidence = 0.91,
        Bbox = new BoundingBox { Left = 0.1, Top = 0.2, Right = 0.4, Bottom = 0.6 },
        ClipRef = "site-a/cam01/6f1c0b22/clip.mp4",
    };

    private static AiEventValidationError SingleError(AiEvent aiEvent)
    {
        var result = AiEventValidator.Validate(aiEvent);
        Assert.False(result.IsValid, $"Expected the event to be rejected, but it passed: {result}");
        return Assert.Single(result.Errors);
    }

    [Fact]
    public void A_complete_event_is_accepted()
    {
        var result = AiEventValidator.Validate(ValidEvent());

        Assert.True(result.IsValid, result.ToString());
    }

    [Fact]
    public void The_optional_fields_may_be_gaps()
    {
        // The documents allow each of these to be absent: rules may be evaluated on our side,
        // a detection can fall outside every zone, `pts` is an open question, not every event is a
        // box, and seam S6 says a failed clip write leaves "an empty `clip_ref`".
        var aiEvent = ValidEvent();
        aiEvent.RuleId = string.Empty;
        aiEvent.ZoneId = string.Empty;
        aiEvent.ClipRef = string.Empty;
        aiEvent.Pts = null;
        aiEvent.Bbox = null;

        var result = AiEventValidator.Validate(aiEvent);

        Assert.True(result.IsValid, result.ToString());
    }

    [Fact]
    public void An_empty_payload_is_rejected()
    {
        var error = SingleError(null!);

        Assert.Equal("event", error.Field);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_missing_event_id_is_rejected(string eventId)
    {
        var aiEvent = ValidEvent();
        aiEvent.EventId = eventId;

        var error = SingleError(aiEvent);

        Assert.Equal("event_id", error.Field);
        Assert.Contains("required", error.Reason);
        Assert.Contains("deduplication key", error.Reason);
    }

    [Fact]
    public void A_missing_camera_id_is_rejected()
    {
        var aiEvent = ValidEvent();
        aiEvent.CameraId = string.Empty;

        Assert.Equal("camera_id", SingleError(aiEvent).Field);
    }

    [Fact]
    public void A_missing_class_is_rejected()
    {
        var aiEvent = ValidEvent();
        aiEvent.Class = string.Empty;

        Assert.Equal("class", SingleError(aiEvent).Field);
    }

    [Theory]
    [InlineData("", "required")]
    [InlineData("person-detector", "no '@' separator")]
    [InlineData("person@detector@2.3.1", "separators")]
    [InlineData("@2.3.1", "empty module id")]
    [InlineData("person-detector@", "empty version")]
    public void An_unparseable_module_id_version_is_rejected(string value, string expectedInReason)
    {
        var aiEvent = ValidEvent();
        aiEvent.ModuleIdVersion = value;

        var error = SingleError(aiEvent);

        Assert.Equal("module_id_version", error.Field);
        Assert.Contains(expectedInReason, error.Reason);
    }

    [Theory]
    [InlineData(-0.1)]
    [InlineData(1.1)]
    [InlineData(95.0)] // A provider that reports a percentage; the adapter has to scale it.
    [InlineData(double.NaN)]
    public void A_confidence_outside_zero_to_one_is_rejected(double confidence)
    {
        var aiEvent = ValidEvent();
        aiEvent.Confidence = confidence;

        var error = SingleError(aiEvent);

        Assert.Equal("confidence", error.Field);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.0)]
    public void The_confidence_bounds_are_inclusive(double confidence)
    {
        var aiEvent = ValidEvent();
        aiEvent.Confidence = confidence;

        Assert.True(AiEventValidator.Validate(aiEvent).IsValid);
    }

    [Theory]
    [InlineData(1.4, 0.2, 1.6, 0.6, "bbox.left")]
    [InlineData(0.1, -0.2, 0.4, 0.6, "bbox.top")]
    [InlineData(0.1, 0.2, 8192.0, 0.6, "bbox.right")] // Raw Dahua grid units that were never converted.
    [InlineData(0.1, 0.2, 0.4, 2.0, "bbox.bottom")]
    public void A_bbox_outside_the_normalised_space_is_rejected(
        double left,
        double top,
        double right,
        double bottom,
        string expectedField)
    {
        var aiEvent = ValidEvent();
        aiEvent.Bbox = new BoundingBox { Left = left, Top = top, Right = right, Bottom = bottom };

        var result = AiEventValidator.Validate(aiEvent);

        Assert.False(result.IsValid);
        var error = Assert.Single(result.Errors, e => e.Field == expectedField);
        Assert.Contains("normalised 0 to 1", error.Reason);
    }

    [Fact]
    public void An_inside_out_bbox_is_rejected()
    {
        var aiEvent = ValidEvent();
        aiEvent.Bbox = new BoundingBox { Left = 0.9, Top = 0.9, Right = 0.1, Bottom = 0.1 };

        var result = AiEventValidator.Validate(aiEvent);

        Assert.False(result.IsValid);
        Assert.Equal(2, result.Errors.Count);
        Assert.All(result.Errors, e => Assert.Equal("bbox", e.Field));
    }

    [Fact]
    public void A_bbox_filling_the_whole_frame_is_accepted()
    {
        var aiEvent = ValidEvent();
        aiEvent.Bbox = new BoundingBox { Left = 0.0, Top = 0.0, Right = 1.0, Bottom = 1.0 };

        Assert.True(AiEventValidator.Validate(aiEvent).IsValid);
    }

    [Fact]
    public void A_missing_ts_utc_is_rejected()
    {
        var aiEvent = ValidEvent();
        aiEvent.TsUtc = null;

        var error = SingleError(aiEvent);

        Assert.Equal("ts_utc", error.Field);
        Assert.Contains("frame time", error.Reason);
    }

    [Fact]
    public void A_ts_utc_that_was_never_set_is_rejected()
    {
        // A protobuf Timestamp that nobody wrote reads as 0, which is 1970-01-01. No CCTV frame is
        // from 1970, so it means "absent" and must not be stored as a real frame time.
        var aiEvent = ValidEvent();
        aiEvent.TsUtc = new Timestamp { Seconds = 0, Nanos = 0 };

        var error = SingleError(aiEvent);

        Assert.Equal("ts_utc", error.Field);
    }

    [Fact]
    public void A_negative_pts_is_rejected()
    {
        var aiEvent = ValidEvent();
        aiEvent.Pts = Duration.FromTimeSpan(TimeSpan.FromSeconds(-2));

        var error = SingleError(aiEvent);

        Assert.Equal("pts", error.Field);
    }

    [Theory]
    [InlineData(0u)] // An absent schema_version field reads as 0.
    [InlineData(2u)]
    [InlineData(7u)]
    public void An_unknown_schema_version_is_rejected_rather_than_accepted(uint version)
    {
        var aiEvent = ValidEvent();
        aiEvent.SchemaVersion = version;

        var error = SingleError(aiEvent);

        Assert.Equal("schema_version", error.Field);
        Assert.Contains("1", error.Reason);
        Assert.Contains("refused", error.Reason);
    }

    [Fact]
    public void An_unknown_schema_version_throws_from_the_throwing_entry_point()
    {
        var aiEvent = ValidEvent();
        aiEvent.SchemaVersion = 99;

        var ex = Assert.Throws<AiEventValidationException>(() => AiEventValidator.ThrowIfInvalid(aiEvent));

        Assert.Contains("schema_version", ex.Message);
        Assert.Contains("99", ex.Message);
        Assert.Equal("schema_version", Assert.Single(ex.Errors).Field);
    }

    [Fact]
    public void The_schema_version_gate_throws_on_its_own()
    {
        var ex = Assert.Throws<UnsupportedSchemaVersionException>(() => EventSchema.EnsureSupported(99));

        Assert.Equal(99u, ex.Version);
        Assert.Contains("schema_version", ex.Message);
        Assert.False(EventSchema.IsSupported(99));
        Assert.True(EventSchema.IsSupported(EventSchema.CurrentVersion));
    }

    [Fact]
    public void Every_bad_field_is_reported_at_once()
    {
        // A provider integration is debugged one log line at a time, so the first failure is not
        // enough: all of them come back together.
        var aiEvent = new AiEvent
        {
            SchemaVersion = EventSchema.CurrentVersion,
            EventId = string.Empty,
            CameraId = string.Empty,
            ModuleIdVersion = "whatever",
            Class = string.Empty,
            Confidence = 4.2,
        };

        var result = AiEventValidator.Validate(aiEvent);

        Assert.False(result.IsValid);
        Assert.Equal(
            ["event_id", "camera_id", "class", "module_id_version", "ts_utc", "confidence"],
            result.Errors.Select(e => e.Field));
        // The combined message is what an operator reads, so every field name has to be in it.
        var message = result.ToString();
        Assert.All(result.Errors, e => Assert.Contains(e.Field, message));
    }

    [Fact]
    public void A_valid_event_does_not_throw()
    {
        AiEventValidator.ThrowIfInvalid(ValidEvent());
    }
}
