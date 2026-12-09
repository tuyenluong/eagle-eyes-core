using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EagleEyes.Data.Migrations;

/// <inheritdoc />
public partial class _20261209225055_RecordingMode : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "recording_mode",
            table: "sites",
            type: "TEXT",
            maxLength: 16,
            nullable: false,
            defaultValue: "VMS");

        migrationBuilder.AddColumn<string>(
            name: "recording_mode_override",
            table: "cameras",
            type: "TEXT",
            maxLength: 16,
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "recording_mode",
            table: "sites");

        migrationBuilder.DropColumn(
            name: "recording_mode_override",
            table: "cameras");
    }
}
