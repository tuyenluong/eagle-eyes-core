using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EagleEyes.Data.Migrations;

/// <inheritdoc />
public partial class _20261208052938_InitialPocSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "sites",
            columns: table => new
            {
                site_id = table.Column<string>(type: "TEXT", nullable: false),
                name = table.Column<string>(type: "TEXT", nullable: false),
                created_at = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sites", x => x.site_id);
            });

        migrationBuilder.CreateTable(
            name: "cameras",
            columns: table => new
            {
                camera_id = table.Column<string>(type: "TEXT", nullable: false),
                site_id = table.Column<string>(type: "TEXT", nullable: false),
                name = table.Column<string>(type: "TEXT", nullable: false),
                endpoint_uuid = table.Column<string>(type: "TEXT", nullable: true),
                mac_address = table.Column<string>(type: "TEXT", nullable: true),
                serial_number = table.Column<string>(type: "TEXT", nullable: true),
                enabled = table.Column<bool>(type: "INTEGER", nullable: false),
                created_at = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_cameras", x => x.camera_id);
                table.ForeignKey(
                    name: "FK_cameras_sites_site_id",
                    column: x => x.site_id,
                    principalTable: "sites",
                    principalColumn: "site_id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "retention_policies",
            columns: table => new
            {
                retention_policy_id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                site_id = table.Column<string>(type: "TEXT", nullable: false),
                target = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                max_age_days = table.Column<int>(type: "INTEGER", nullable: false),
                max_size_bytes = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_retention_policies", x => x.retention_policy_id);
                table.ForeignKey(
                    name: "FK_retention_policies_sites_site_id",
                    column: x => x.site_id,
                    principalTable: "sites",
                    principalColumn: "site_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "camera_streams",
            columns: table => new
            {
                camera_stream_id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                camera_id = table.Column<string>(type: "TEXT", nullable: false),
                kind = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                rtsp_url = table.Column<string>(type: "TEXT", nullable: false),
                codec = table.Column<string>(type: "TEXT", nullable: true),
                width = table.Column<int>(type: "INTEGER", nullable: true),
                height = table.Column<int>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_camera_streams", x => x.camera_stream_id);
                table.ForeignKey(
                    name: "FK_camera_streams_cameras_camera_id",
                    column: x => x.camera_id,
                    principalTable: "cameras",
                    principalColumn: "camera_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "events",
            columns: table => new
            {
                id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                event_id = table.Column<string>(type: "TEXT", nullable: false),
                camera_id = table.Column<string>(type: "TEXT", nullable: false),
                rule_id = table.Column<string>(type: "TEXT", nullable: true),
                module_id_version = table.Column<string>(type: "TEXT", nullable: false),
                @class = table.Column<string>(name: "class", type: "TEXT", nullable: false),
                zone_id = table.Column<string>(type: "TEXT", nullable: true),
                ts_utc = table.Column<string>(type: "TEXT", nullable: false),
                pts = table.Column<long>(type: "INTEGER", nullable: true),
                confidence = table.Column<double>(type: "REAL", nullable: false),
                bbox_left = table.Column<double>(type: "REAL", nullable: true),
                bbox_top = table.Column<double>(type: "REAL", nullable: true),
                bbox_right = table.Column<double>(type: "REAL", nullable: true),
                bbox_bottom = table.Column<double>(type: "REAL", nullable: true),
                clip_ref = table.Column<string>(type: "TEXT", nullable: true),
                schema_version = table.Column<uint>(type: "INTEGER", nullable: false),
                received_at = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_events", x => x.id);
                table.UniqueConstraint("ux_events_event_id", x => x.event_id);
                table.CheckConstraint("ck_events_bbox_normalised", "(bbox_left IS NULL AND bbox_top IS NULL AND bbox_right IS NULL AND bbox_bottom IS NULL) OR (bbox_left BETWEEN 0 AND 1 AND bbox_top BETWEEN 0 AND 1 AND bbox_right BETWEEN 0 AND 1 AND bbox_bottom BETWEEN 0 AND 1)");
                table.CheckConstraint("ck_events_confidence", "confidence BETWEEN 0 AND 1");
                table.ForeignKey(
                    name: "FK_events_cameras_camera_id",
                    column: x => x.camera_id,
                    principalTable: "cameras",
                    principalColumn: "camera_id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "recording_segments",
            columns: table => new
            {
                recording_segment_id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                camera_id = table.Column<string>(type: "TEXT", nullable: false),
                path = table.Column<string>(type: "TEXT", nullable: false),
                started_at = table.Column<string>(type: "TEXT", nullable: false),
                ended_at = table.Column<string>(type: "TEXT", nullable: true),
                size_bytes = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_recording_segments", x => x.recording_segment_id);
                table.ForeignKey(
                    name: "FK_recording_segments_cameras_camera_id",
                    column: x => x.camera_id,
                    principalTable: "cameras",
                    principalColumn: "camera_id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "clips",
            columns: table => new
            {
                clip_id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                event_id = table.Column<string>(type: "TEXT", nullable: false),
                camera_id = table.Column<string>(type: "TEXT", nullable: false),
                object_key = table.Column<string>(type: "TEXT", nullable: false),
                started_at = table.Column<string>(type: "TEXT", nullable: false),
                ended_at = table.Column<string>(type: "TEXT", nullable: false),
                size_bytes = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_clips", x => x.clip_id);
                table.ForeignKey(
                    name: "FK_clips_events_event_id",
                    column: x => x.event_id,
                    principalTable: "events",
                    principalColumn: "event_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "snapshots",
            columns: table => new
            {
                snapshot_id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                event_id = table.Column<string>(type: "TEXT", nullable: false),
                object_key = table.Column<string>(type: "TEXT", nullable: false),
                captured_at = table.Column<string>(type: "TEXT", nullable: false),
                size_bytes = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_snapshots", x => x.snapshot_id);
                table.ForeignKey(
                    name: "FK_snapshots_events_event_id",
                    column: x => x.event_id,
                    principalTable: "events",
                    principalColumn: "event_id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "ux_camera_streams_camera_id_kind",
            table: "camera_streams",
            columns: new[] { "camera_id", "kind" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_cameras_site_id",
            table: "cameras",
            column: "site_id");

        migrationBuilder.CreateIndex(
            name: "ux_cameras_endpoint_uuid",
            table: "cameras",
            column: "endpoint_uuid",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_clips_event_id",
            table: "clips",
            column: "event_id");

        migrationBuilder.CreateIndex(
            name: "ux_clips_object_key",
            table: "clips",
            column: "object_key",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_events_camera_id_ts_utc",
            table: "events",
            columns: new[] { "camera_id", "ts_utc" });

        migrationBuilder.CreateIndex(
            name: "ix_recording_segments_camera_id_started_at",
            table: "recording_segments",
            columns: new[] { "camera_id", "started_at" });

        migrationBuilder.CreateIndex(
            name: "ux_retention_policies_site_id_target",
            table: "retention_policies",
            columns: new[] { "site_id", "target" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "ix_snapshots_event_id",
            table: "snapshots",
            column: "event_id");

        migrationBuilder.CreateIndex(
            name: "ux_snapshots_object_key",
            table: "snapshots",
            column: "object_key",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "camera_streams");

        migrationBuilder.DropTable(
            name: "clips");

        migrationBuilder.DropTable(
            name: "recording_segments");

        migrationBuilder.DropTable(
            name: "retention_policies");

        migrationBuilder.DropTable(
            name: "snapshots");

        migrationBuilder.DropTable(
            name: "events");

        migrationBuilder.DropTable(
            name: "cameras");

        migrationBuilder.DropTable(
            name: "sites");
    }
}
