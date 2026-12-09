using EagleEyes.Core;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace EagleEyes.Data;

/// <summary>
/// The POC subset of the VMS database. Timestamps and geometry decisions are recorded here.
/// </summary>
/// <remarks>
/// TIMESTAMPS. Every instant is stored as TEXT in a fixed-width UTC form, <c>yyyy-MM-ddTHH:mm:ss.ffffffZ</c>
/// (microseconds, the precision PostgreSQL timestamptz has). Fixed width makes lexical order equal
/// chronological order, so the (camera_id, started_at) index range-scans correctly; the default EF
/// SQLite text format trims trailing zeros and does not sort. The text is valid ISO-8601 that PostgreSQL
/// casts to timestamptz unchanged, so the move needs a type change but no value rewrite. The instant is
/// always UTC; a local time is never stored (D16).
///
/// GEOMETRY. Normalised 0-1 doubles in plain columns (D8), CHECKed to the range. No geometry type, no
/// JSON blob: a bbox is four double columns, which PostgreSQL has as double precision.
/// </remarks>
public sealed class EagleEyesDbContext(DbContextOptions<EagleEyesDbContext> options) : DbContext(options)
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'";

    public DbSet<Site> Sites => Set<Site>();
    public DbSet<Camera> Cameras => Set<Camera>();
    public DbSet<CameraStream> CameraStreams => Set<CameraStream>();
    public DbSet<RecordingSegment> RecordingSegments => Set<RecordingSegment>();
    public DbSet<RecordingGap> RecordingGaps => Set<RecordingGap>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<Clip> Clips => Set<Clip>();
    public DbSet<Snapshot> Snapshots => Set<Snapshot>();
    public DbSet<RetentionPolicy> RetentionPolicies => Set<RetentionPolicy>();

    /// <summary>Instant to fixed-width UTC text.</summary>
    public static string ToText(DateTimeOffset value) =>
        value.UtcDateTime.ToString(Format, CultureInfo.InvariantCulture);

    /// <summary>Fixed-width UTC text to instant.</summary>
    public static DateTimeOffset FromText(string value) =>
        new(DateTime.SpecifyKind(
            DateTime.ParseExact(value, Format, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal),
            DateTimeKind.Utc));

    /// <summary>
    /// The instant as the column can hold it: truncated, never rounded, to whole microseconds, in UTC.
    /// </summary>
    /// <remarks>
    /// The column keeps microseconds but <see cref="DateTimeOffset"/> keeps 100 ns ticks. A caller must
    /// not hold a finer value in memory and believe it was stored: what was read back would differ from
    /// what was written. Truncating, not rounding, keeps an instant from moving past a later one.
    /// For every x, <c>FromText(ToText(x)) == ToStoredPrecision(x)</c>.
    /// </remarks>
    /// <param name="value">Any instant.</param>
    /// <returns>The same instant at the column's precision, with a zero offset.</returns>
    public static DateTimeOffset ToStoredPrecision(DateTimeOffset value)
    {
        const long TicksPerMicrosecond = 10;
        var utcTicks = value.UtcTicks;
        return new DateTimeOffset(utcTicks - (utcTicks % TicksPerMicrosecond), TimeSpan.Zero);
    }

    /// <inheritdoc />
    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        // Normalise here, not in each writer: SaveChanges is the one path every row takes to the
        // microsecond column, so the tracked entity then equals what a later query returns.
        NormaliseInstants();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    /// <inheritdoc />
    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        // Normalise here, not in each writer: SaveChanges is the one path every row takes to the
        // microsecond column, so the tracked entity then equals what a later query returns.
        NormaliseInstants();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    // The column is coarser than the CLR type, so every writer is brought to the column's precision
    // here: the tracked entity then equals the row a later query returns, whichever table it is.
    private void NormaliseInstants()
    {
        foreach (var entry in ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
            {
                continue;
            }

            foreach (var property in entry.Metadata.GetProperties())
            {
                var clr = property.ClrType;
                if (clr != typeof(DateTimeOffset) && clr != typeof(DateTimeOffset?))
                {
                    continue;
                }

                var member = entry.Property(property.Name);
                if (member.CurrentValue is DateTimeOffset current)
                {
                    var stored = ToStoredPrecision(current);
                    if (stored != current || current.Offset != TimeSpan.Zero)
                    {
                        member.CurrentValue = stored;
                    }
                }
            }
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTimeOffset>()
            .HaveConversion<UtcTextConverter>();
        configurationBuilder.Properties<DateTimeOffset?>()
            .HaveConversion<UtcTextConverter>();
        // Enums are stored by name so the column reads without a lookup and survives reordering.
        configurationBuilder.Properties<StreamKind>().HaveConversion<string>().HaveMaxLength(16);
        configurationBuilder.Properties<RetentionTarget>().HaveConversion<string>().HaveMaxLength(32);
        configurationBuilder.Properties<SegmentStartClock>().HaveConversion<string>().HaveMaxLength(16);
        configurationBuilder.Properties<RecordingMode>().HaveConversion<string>().HaveMaxLength(16);
        configurationBuilder.Properties<GapReason>().HaveConversion<string>().HaveMaxLength(32);
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Site>(e =>
        {
            e.ToTable("sites");
            e.HasKey(x => x.SiteId);
            e.Property(x => x.RecordingMode).HasDefaultValue(RecordingMode.VMS);
        });

        b.Entity<Camera>(e =>
        {
            e.ToTable("cameras");
            e.HasKey(x => x.CameraId);
            e.HasOne(x => x.Site).WithMany(s => s.Cameras).HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.SiteId).HasDatabaseName("ix_cameras_site_id");
            e.HasIndex(x => x.EndpointUuid).IsUnique().HasDatabaseName("ux_cameras_endpoint_uuid");
            e.HasIndex(x => x.StreamPath).IsUnique().HasDatabaseName("ux_cameras_stream_path");
        });

        b.Entity<CameraStream>(e =>
        {
            e.ToTable("camera_streams");
            e.HasKey(x => x.CameraStreamId);
            e.HasOne(x => x.Camera).WithMany(c => c.Streams).HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.CameraId, x.Kind }).IsUnique().HasDatabaseName("ux_camera_streams_camera_id_kind");
        });

        b.Entity<RecordingSegment>(e =>
        {
            e.ToTable("recording_segments", t =>
                t.HasCheckConstraint("ck_recording_segments_start_clock", "start_clock IN ('Wall', 'File')"));
            e.HasKey(x => x.RecordingSegmentId);
            e.HasOne(x => x.Camera).WithMany().HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Restrict);
            // Playback lookup: the segment covering an instant for one camera.
            e.HasIndex(x => new { x.CameraId, x.StartedAt }).HasDatabaseName("ix_recording_segments_camera_id_started_at");
        });

        b.Entity<RecordingGap>(e =>
        {
            e.ToTable("recording_gaps", t =>
            {
                // Text comparison is time comparison because the timestamp text is fixed width.
                t.HasCheckConstraint("ck_recording_gaps_ended_after_started", "ended_at > started_at");
                t.HasCheckConstraint("ck_recording_gaps_reason",
                    "reason IN ('ProcessExited', 'CameraUnreachable', 'ServiceDown', 'Unknown', 'StartFailed')");
            });
            e.HasKey(x => x.RecordingGapId);
            e.HasOne(x => x.Camera).WithMany().HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Restrict);
            // Timeline lookup: the gaps overlapping a window for one camera.
            e.HasIndex(x => new { x.CameraId, x.StartedAt }).HasDatabaseName("ix_recording_gaps_camera_id_started_at");
        });

        b.Entity<Event>(e =>
        {
            e.ToTable("events", t =>
            {
                t.HasCheckConstraint("ck_events_bbox_normalised",
                    "(bbox_left IS NULL AND bbox_top IS NULL AND bbox_right IS NULL AND bbox_bottom IS NULL) OR " +
                    "(bbox_left BETWEEN 0 AND 1 AND bbox_top BETWEEN 0 AND 1 AND bbox_right BETWEEN 0 AND 1 AND bbox_bottom BETWEEN 0 AND 1)");
                t.HasCheckConstraint("ck_events_confidence", "confidence BETWEEN 0 AND 1");
            });
            e.HasKey(x => x.Id);
            e.Property(x => x.EventClass).HasColumnName("class");
            // D6: deduplication is a database guarantee, not application code. An alternate key is a
            // UNIQUE index in the database and lets clips and snapshots reference the provider id.
            e.HasAlternateKey(x => x.EventId).HasName("ux_events_event_id");
            e.HasOne(x => x.Camera).WithMany().HasForeignKey(x => x.CameraId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.CameraId, x.TsUtc }).HasDatabaseName("ix_events_camera_id_ts_utc");
        });

        b.Entity<Clip>(e =>
        {
            e.ToTable("clips");
            e.HasKey(x => x.ClipId);
            e.HasOne(x => x.Event).WithMany().HasForeignKey(x => x.EventId).HasPrincipalKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.EventId).HasDatabaseName("ix_clips_event_id");
            e.HasIndex(x => x.ObjectKey).IsUnique().HasDatabaseName("ux_clips_object_key");
        });

        b.Entity<Snapshot>(e =>
        {
            e.ToTable("snapshots");
            e.HasKey(x => x.SnapshotId);
            e.HasOne(x => x.Event).WithMany().HasForeignKey(x => x.EventId).HasPrincipalKey(x => x.EventId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.EventId).HasDatabaseName("ix_snapshots_event_id");
            e.HasIndex(x => x.ObjectKey).IsUnique().HasDatabaseName("ux_snapshots_object_key");
        });

        b.Entity<RetentionPolicy>(e =>
        {
            e.ToTable("retention_policies");
            e.HasKey(x => x.RetentionPolicyId);
            e.HasOne(x => x.Site).WithMany().HasForeignKey(x => x.SiteId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.SiteId, x.Target }).IsUnique().HasDatabaseName("ux_retention_policies_site_id_target");
        });

        // snake_case column names, matching the notes (event_id, ts_utc, clip_ref).
        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var p in entity.GetProperties())
            {
                if (p.GetColumnName() is { } name && p.FindAnnotation("Relational:ColumnName") is null)
                {
                    p.SetColumnName(Snake(name));
                }
            }
        }
    }

    private static string Snake(string s) => Regex.Replace(s, "(?<=[a-z0-9])([A-Z])", "_$1").ToLowerInvariant();

    private sealed class UtcTextConverter() : ValueConverter<DateTimeOffset, string>(
        v => ToText(v), v => FromText(v));
}
