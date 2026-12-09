using EagleEyes.Contracts;
using EagleEyes.Contracts.V1;

namespace EagleEyes.Core.Tests;

/// <summary>
/// Pins the generated event type against the Integration Contract note. If someone adds, removes or
/// reorders a field in <c>vms.proto</c>, this test is what tells them the note has to change first.
/// </summary>
public class AiEventSchemaTests
{
    /// <summary>
    /// The schema from the Integration Contract note, quoted verbatim:
    /// "event_id, camera_id, rule_id, module_id@version, class, zone_id,
    ///  ts_utc, pts, confidence, bbox, clip_ref".
    /// <para>
    /// One rename: <c>module_id@version</c> is carried in a field named <c>module_id_version</c>,
    /// because a protobuf field name cannot contain '@'. The VALUE keeps the '@' and is parsed by
    /// <see cref="ModuleVersion"/>, which is what <see cref="ModuleIdVersionKeepsTheAtSign"/> below
    /// checks.
    /// </para>
    /// </summary>
    private static readonly string[] ContractFields =
    [
        "event_id",
        "camera_id",
        "rule_id",
        "module_id_version",
        "class",
        "zone_id",
        "ts_utc",
        "pts",
        "confidence",
        "bbox",
        "clip_ref",
    ];

    [Fact]
    public void Event_carries_the_contract_fields_in_the_contract_order()
    {
        var fields = AiEvent.Descriptor.Fields.InFieldNumberOrder()
            .Select(f => f.Name)
            .Where(name => name != "schema_version")
            .ToArray();

        Assert.Equal(ContractFields, fields);
    }

    [Fact]
    public void Event_carries_nothing_beyond_the_contract_except_the_schema_version()
    {
        var extra = AiEvent.Descriptor.Fields.InFieldNumberOrder()
            .Select(f => f.Name)
            .Except(ContractFields)
            .ToArray();

        Assert.Equal(["schema_version"], extra);
    }

    [Fact]
    public void ModuleIdVersionKeepsTheAtSign()
    {
        var aiEvent = new AiEvent { ModuleIdVersion = "person-detector@2.3.1" };

        var parsed = ModuleVersion.Parse(aiEvent.ModuleIdVersion);

        Assert.Equal("person-detector", parsed.ModuleId);
        Assert.Equal("2.3.1", parsed.Version);
        Assert.Equal("person-detector@2.3.1", parsed.ToString());
    }

    [Fact]
    public void Event_lives_in_the_versioned_proto_package()
    {
        // Seam S12 is versioned by "the `.proto` package version". If this ever reads v2, the
        // client and the service have to be shipped together.
        Assert.Equal("eagleeyes.v1", AiEvent.Descriptor.File.Package);
    }

    [Fact]
    public void The_camera_list_is_not_duplicated_in_the_vms_service()
    {
        // The camera list is CameraService.ListCameras in camera.proto. A second camera list in
        // vms.proto is the exact drift this card exists to prevent.
        var methods = VmsService.Descriptor.Methods.Select(m => m.Name).ToArray();

        Assert.Equal(["StreamEvents", "GetConfig", "ListSegments"], methods);
        Assert.Equal(["ListCameras", "AddCamera", "RemoveCamera", "SetCameraRecordingMode", "SetSiteRecordingMode"], CameraService.Descriptor.Methods.Select(m => m.Name).ToArray());
    }

    [Fact]
    public void The_event_feed_is_server_streaming()
    {
        var streamEvents = VmsService.Descriptor.FindMethodByName("StreamEvents");

        Assert.False(streamEvents.IsClientStreaming);
        Assert.True(streamEvents.IsServerStreaming);
        // The stream wraps the unchanged AiEvent with a server cursor for catch-up on reconnect.
        Assert.Equal(StreamedEvent.Descriptor, streamEvents.OutputType);
        Assert.Equal(AiEvent.Descriptor, StreamedEvent.Descriptor.FindFieldByNumber(2).MessageType);
        Assert.Equal("resume_after", StreamEventsRequest.Descriptor.FindFieldByNumber(2).Name);
    }

    [Fact]
    public void The_config_read_carries_a_config_version_that_only_goes_up()
    {
        // Seam S7 versions the config by "`config_version`, an integer that only goes up".
        var field = GetConfigResponse.Descriptor.FindFieldByName("config_version");

        Assert.NotNull(field);
        Assert.Equal(Google.Protobuf.Reflection.FieldType.UInt64, field.FieldType);
    }
}
