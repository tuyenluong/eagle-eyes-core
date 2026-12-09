using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EagleEyes.Data.Migrations;

/// <inheritdoc />
public partial class _20261209160130_CameraStreamPathAndRemoval : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "removed_at",
            table: "cameras",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "stream_path",
            table: "cameras",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ux_cameras_stream_path",
            table: "cameras",
            column: "stream_path",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ux_cameras_stream_path",
            table: "cameras");

        migrationBuilder.DropColumn(
            name: "removed_at",
            table: "cameras");

        migrationBuilder.DropColumn(
            name: "stream_path",
            table: "cameras");
    }
}
