using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EagleEyes.Data.Migrations;

/// <inheritdoc />
public partial class _20261208162435_RecorderIndexSchema : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "frame_count",
            table: "recording_segments",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "start_clock",
            table: "recording_segments",
            type: "TEXT",
            maxLength: 16,
            nullable: false,
            // Every segment written before this column existed was opened with a wall-clock stamp.
            defaultValue: "Wall");

        migrationBuilder.CreateTable(
            name: "recording_gaps",
            columns: table => new
            {
                recording_gap_id = table.Column<long>(type: "INTEGER", nullable: false)
                    .Annotation("Sqlite:Autoincrement", true),
                camera_id = table.Column<string>(type: "TEXT", nullable: false),
                started_at = table.Column<string>(type: "TEXT", nullable: false),
                ended_at = table.Column<string>(type: "TEXT", nullable: false),
                reason = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                detail = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_recording_gaps", x => x.recording_gap_id);
                table.CheckConstraint("ck_recording_gaps_ended_after_started", "ended_at > started_at");
                table.CheckConstraint("ck_recording_gaps_reason", "reason IN ('ProcessExited', 'CameraUnreachable', 'ServiceDown', 'Unknown')");
                table.ForeignKey(
                    name: "FK_recording_gaps_cameras_camera_id",
                    column: x => x.camera_id,
                    principalTable: "cameras",
                    principalColumn: "camera_id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.AddCheckConstraint(
            name: "ck_recording_segments_start_clock",
            table: "recording_segments",
            sql: "start_clock IN ('Wall', 'File')");

        migrationBuilder.CreateIndex(
            name: "ix_recording_gaps_camera_id_started_at",
            table: "recording_gaps",
            columns: new[] { "camera_id", "started_at" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "recording_gaps");

        migrationBuilder.DropCheckConstraint(
            name: "ck_recording_segments_start_clock",
            table: "recording_segments");

        migrationBuilder.DropColumn(
            name: "frame_count",
            table: "recording_segments");

        migrationBuilder.DropColumn(
            name: "start_clock",
            table: "recording_segments");
    }
}
