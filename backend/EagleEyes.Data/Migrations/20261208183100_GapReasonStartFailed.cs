using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EagleEyes.Data.Migrations;

/// <inheritdoc />
public partial class _20261208183100_GapReasonStartFailed : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_recording_gaps_reason",
            table: "recording_gaps");

        migrationBuilder.AddCheckConstraint(
            name: "ck_recording_gaps_reason",
            table: "recording_gaps",
            sql: "reason IN ('ProcessExited', 'CameraUnreachable', 'ServiceDown', 'Unknown', 'StartFailed')");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // The older constraint refuses StartFailed, so those rows revert to the reason they had before it existed.
        migrationBuilder.Sql("UPDATE recording_gaps SET reason = 'ProcessExited' WHERE reason = 'StartFailed'");

        migrationBuilder.DropCheckConstraint(
            name: "ck_recording_gaps_reason",
            table: "recording_gaps");

        migrationBuilder.AddCheckConstraint(
            name: "ck_recording_gaps_reason",
            table: "recording_gaps",
            sql: "reason IN ('ProcessExited', 'CameraUnreachable', 'ServiceDown', 'Unknown')");
    }
}
