using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace EagleEyes.Data.Migrations;

/// <inheritdoc />
public partial class _20261209230617_RingRetentionMinutes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "ring_retention_minutes",
            table: "cameras",
            type: "INTEGER",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "ring_retention_minutes",
            table: "cameras");
    }
}
