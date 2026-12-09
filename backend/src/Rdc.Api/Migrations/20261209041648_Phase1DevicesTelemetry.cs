using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class Phase1DevicesTelemetry : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "os_edition",
                table: "heartbeats",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "qc_notes",
                table: "devices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "qc_passed_at",
                table: "devices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "qc_signed_off_by",
                table: "devices",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "os_edition",
                table: "heartbeats");

            migrationBuilder.DropColumn(
                name: "qc_notes",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "qc_passed_at",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "qc_signed_off_by",
                table: "devices");
        }
    }
}
