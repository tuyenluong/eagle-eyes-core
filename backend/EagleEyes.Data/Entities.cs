using EagleEyes.Core;

namespace EagleEyes.Data;

// Names come from the Integration Contract event schema (event columns), the Recorder/Integration
// Contract S5 line "segment path, camera, start, end, size" (segment columns), D2 (stream kinds) and the
// Clip Store note ("clip_ref", object key scheme, retention by age and size, separate per target).
// The "VMS database model" note listed on the Kanban board does not exist yet, so table and column
// names for entities outside the event schema are the closest the existing notes allow.
// Every timestamp is an instant in UTC (see EagleEyesDbContext for how it is stored).

/// <summary>A customer site. Owns cameras and retention policies.</summary>
public sealed class Site
{
    public string SiteId { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Recording mode of every camera at the site that has no override of its own.</summary>
    public RecordingMode RecordingMode { get; set; } = RecordingMode.VMS;
    public DateTimeOffset CreatedAt { get; set; }
    public List<Camera> Cameras { get; set; } = [];
}

/// <summary>A camera. <see cref="CameraId"/> is the same lower-case id the event carries.</summary>
public sealed class Camera
{
    public string CameraId { get; set; } = "";
    public string SiteId { get; set; } = "";
    public string Name { get; set; } = "";
    // "Match devices by endpoint UUID, MAC address or serial number. Never match by IP address" (VMS Service).
    public string? EndpointUuid { get; set; }
    public string? MacAddress { get; set; }
    public string? SerialNumber { get; set; }
    public bool Enabled { get; set; } = true;
    /// <summary>MediaMTX path the client pulls from. Unique; null for rows created before the camera API.</summary>
    public string? StreamPath { get; set; }
    /// <summary>
    /// Set when an operator removed the camera while segments or events still reference it. The row stays so
    /// that footage and events stay intact until retention removes them; the camera leaves the camera list.
    /// </summary>
    public DateTimeOffset? RemovedAt { get; set; }
    /// <summary>Per-camera recording mode. Null means the site default applies.</summary>
    public RecordingMode? RecordingModeOverride { get; set; }
    /// <summary>
    /// Minutes a Hybrid camera keeps its own segments (the ring). Null means no ring age: the global
    /// retention rules apply. Ignored when the camera's effective recording mode is not Hybrid.
    /// </summary>
    public int? RingRetentionMinutes { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public Site? Site { get; set; }
    public List<CameraStream> Streams { get; set; } = [];
}

/// <summary>Stream kinds, D2: "Three streams per camera: main, sub, third".</summary>
public enum StreamKind
{
    Main = 0,
    Sub = 1,
    Third = 2,
}

/// <summary>One of a camera's three streams. The URL must not embed credentials.</summary>
public sealed class CameraStream
{
    public long CameraStreamId { get; set; }
    public string CameraId { get; set; } = "";
    public StreamKind Kind { get; set; }
    public string RtspUrl { get; set; } = "";
    public string? Codec { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public Camera? Camera { get; set; }
}

/// <summary>One file of the 24/7 recording (S5: "segment path, camera, start, end, size").</summary>
public sealed class RecordingSegment
{
    public long RecordingSegmentId { get; set; }
    public string CameraId { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>Null while the segment is still being written.</summary>
    public DateTimeOffset? EndedAt { get; set; }
    public long SizeBytes { get; set; }
    /// <summary>
    /// Frames in the segment as counted by the recorder. Null until the segment closes. The FFmpeg
    /// <c>segment_list</c> file carries a constant two-frame bias and must never be used for times.
    /// </summary>
    public long? FrameCount { get; set; }
    /// <summary>Which clock gave <see cref="StartedAt"/>.</summary>
    public SegmentStartClock StartClock { get; set; } = SegmentStartClock.Wall;
    public Camera? Camera { get; set; }
}

/// <summary>Which clock a segment's <c>started_at</c> came from.</summary>
public enum SegmentStartClock
{
    /// <summary>The wall-clock time the recorder stamped when it opened the segment.</summary>
    Wall = 0,
    /// <summary>Derived from the file.</summary>
    File = 1,
}

/// <summary>Why the recording of a camera stopped for a while.</summary>
public enum GapReason
{
    ProcessExited = 0,
    CameraUnreachable = 1,
    ServiceDown = 2,
    Unknown = 3,
    StartFailed = 4,
}

/// <summary>A span with no recording for one camera. Stored as data so the timeline can draw it.</summary>
public sealed class RecordingGap
{
    public long RecordingGapId { get; set; }
    public string CameraId { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    /// <summary>Always later than <see cref="StartedAt"/>; the database refuses anything else.</summary>
    public DateTimeOffset EndedAt { get; set; }
    public GapReason Reason { get; set; }
    /// <summary>Free text, e.g. the last stderr line or the exit code.</summary>
    public string? Detail { get; set; }
    public Camera? Camera { get; set; }
}

/// <summary>
/// An analytics event. Field names follow the contract: event_id, camera_id, rule_id,
/// module_id@version, class, zone_id, ts_utc, pts, confidence, bbox, clip_ref.
/// </summary>
public sealed class Event
{
    public long Id { get; set; }
    /// <summary>Provider-issued deduplication key (D6). Unique in the database.</summary>
    public string EventId { get; set; } = "";
    public string CameraId { get; set; } = "";
    public string? RuleId { get; set; }
    /// <summary>The <c>module_id@version</c> token, with the '@' kept.</summary>
    public string ModuleIdVersion { get; set; } = "";
    /// <summary>Column <c>class</c>.</summary>
    public string EventClass { get; set; } = "";
    public string? ZoneId { get; set; }
    /// <summary>Frame time, UTC.</summary>
    public DateTimeOffset TsUtc { get; set; }
    /// <summary>Offset of the frame in its stream, whole microseconds. Null when the provider sent none.</summary>
    public long? Pts { get; set; }
    public double Confidence { get; set; }
    // bbox in normalised 0-1 space (D8): four columns, all null or all set.
    public double? BboxLeft { get; set; }
    public double? BboxTop { get; set; }
    public double? BboxRight { get; set; }
    public double? BboxBottom { get; set; }
    public string? ClipRef { get; set; }
    public uint SchemaVersion { get; set; }
    /// <summary>When this service stored it. Arrival time, never used to place an overlay (D16).</summary>
    public DateTimeOffset ReceivedAt { get; set; }
    public Camera? Camera { get; set; }
}

/// <summary>An event clip in the object store, cut from the 24/7 segments (D5).</summary>
public sealed class Clip
{
    public long ClipId { get; set; }
    /// <summary>The provider <c>event_id</c>, not the surrogate key.</summary>
    public string EventId { get; set; } = "";
    public string CameraId { get; set; } = "";
    /// <summary>Object key, layout <c>site/camera/event/clip</c>.</summary>
    public string ObjectKey { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset EndedAt { get; set; }
    public long SizeBytes { get; set; }
    public Event? Event { get; set; }
}

/// <summary>An event snapshot in the object store.</summary>
public sealed class Snapshot
{
    public long SnapshotId { get; set; }
    public string EventId { get; set; } = "";
    public string ObjectKey { get; set; } = "";
    public DateTimeOffset CapturedAt { get; set; }
    public long SizeBytes { get; set; }
    public Event? Event { get; set; }
}

/// <summary>Where retention applies. The Clip Store note: the two targets are enforced separately.</summary>
public enum RetentionTarget
{
    RecordingVolume = 0,
    ObjectStore = 1,
}

/// <summary>"Retention: by age and size", one row per site and target.</summary>
public sealed class RetentionPolicy
{
    public long RetentionPolicyId { get; set; }
    public string SiteId { get; set; } = "";
    public RetentionTarget Target { get; set; }
    public int MaxAgeDays { get; set; }
    public long? MaxSizeBytes { get; set; }
    public Site? Site { get; set; }
}
