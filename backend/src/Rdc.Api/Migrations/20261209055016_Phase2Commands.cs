using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class Phase2Commands : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_policies_name_version",
                table: "policies");

            migrationBuilder.AddColumn<Guid>(
                name: "agent_event_id",
                table: "security_events",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "retired_at",
                table: "policies",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "retired_epoch",
                table: "policies",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "business_critical_acknowledged",
                table: "commands",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "envelope",
                table: "commands",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "queued_at",
                table: "commands",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "receipt",
                table: "commands",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "result",
                table: "commands",
                type: "jsonb",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_security_events_agent_event_id",
                table: "security_events",
                column: "agent_event_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_policies_name_version",
                table: "policies",
                columns: new[] { "name", "version" },
                unique: true,
                filter: "version > 0");

            migrationBuilder.CreateIndex(
                name: "ix_policies_scope_scope_target_id_status",
                table: "policies",
                columns: new[] { "scope", "scope_target_id", "status" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_security_events_agent_event_id",
                table: "security_events");

            migrationBuilder.DropIndex(
                name: "ix_policies_name_version",
                table: "policies");

            migrationBuilder.DropIndex(
                name: "ix_policies_scope_scope_target_id_status",
                table: "policies");

            migrationBuilder.DropColumn(
                name: "agent_event_id",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "retired_at",
                table: "policies");

            migrationBuilder.DropColumn(
                name: "retired_epoch",
                table: "policies");

            migrationBuilder.DropColumn(
                name: "business_critical_acknowledged",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "envelope",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "queued_at",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "receipt",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "result",
                table: "commands");

            migrationBuilder.CreateIndex(
                name: "ix_policies_name_version",
                table: "policies",
                columns: new[] { "name", "version" },
                unique: true);
        }
    }
}
