using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class T1Tracking : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "location_enabled",
                table: "tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "software_inventory_enabled",
                table: "tenants",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddUniqueConstraint(
                name: "ak_security_events_tenant_id_id",
                table: "security_events",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.CreateTable(
                name: "alert_channels",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    target = table.Column<string>(type: "text", nullable: false),
                    secret_wrapped = table.Column<byte[]>(type: "bytea", nullable: true),
                    min_severity = table.Column<string>(type: "text", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_channels", x => x.id);
                    table.UniqueConstraint("ak_alert_channels_tenant_id_id", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("ck_alert_channels_kind", "kind IN ('email','webhook')");
                });

            migrationBuilder.CreateTable(
                name: "installed_software",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<string>(type: "text", nullable: true),
                    publisher = table.Column<string>(type: "text", nullable: true),
                    reported_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_installed_software", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "lost_modes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    category = table.Column<string>(type: "text", nullable: false),
                    contract_id = table.Column<Guid>(type: "uuid", nullable: true),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    applied_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_by = table.Column<string>(type: "text", nullable: true),
                    location_status = table.Column<string>(type: "text", nullable: true),
                    location_status_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lost_modes", x => x.id);
                    table.UniqueConstraint("ak_lost_modes_tenant_id_id", x => new { x.tenant_id, x.id });
                    table.CheckConstraint("ck_lost_modes_category", "category IN ('lost','stolen')");
                    table.ForeignKey(
                        name: "fk_lost_modes_commands_tenant_id_id",
                        columns: x => new { x.tenant_id, x.id },
                        principalTable: "commands",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "alert_deliveries",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    channel_id = table.Column<Guid>(type: "uuid", nullable: false),
                    security_event_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    delivered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_error = table.Column<string>(type: "text", nullable: true),
                    last_error_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_deliveries", x => x.id);
                    table.ForeignKey(
                        name: "fk_alert_deliveries_alert_channels_tenant_id_channel_id",
                        columns: x => new { x.tenant_id, x.channel_id },
                        principalTable: "alert_channels",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_alert_deliveries_security_events_tenant_id_security_event_id",
                        columns: x => new { x.tenant_id, x.security_event_id },
                        principalTable: "security_events",
                        principalColumns: new[] { "tenant_id", "id" });
                });

            migrationBuilder.CreateTable(
                name: "location_samples",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    lost_mode_id = table.Column<Guid>(type: "uuid", nullable: false),
                    latitude = table.Column<double>(type: "double precision", nullable: false),
                    longitude = table.Column<double>(type: "double precision", nullable: false),
                    accuracy_m = table.Column<int>(type: "integer", nullable: false),
                    captured_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_location_samples", x => x.id);
                    table.CheckConstraint("ck_location_samples_range", "latitude BETWEEN -90 AND 90 AND longitude BETWEEN -180 AND 180");
                    table.ForeignKey(
                        name: "fk_location_samples_lost_modes_tenant_id_lost_mode_id",
                        columns: x => new { x.tenant_id, x.lost_mode_id },
                        principalTable: "lost_modes",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_alert_deliveries_channel_id_created_at",
                table: "alert_deliveries",
                columns: new[] { "tenant_id", "channel_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_deliveries_next_attempt_at",
                table: "alert_deliveries",
                columns: new[] { "tenant_id", "next_attempt_at" },
                filter: "status = 'pending'");

            migrationBuilder.CreateIndex(
                name: "ix_alert_deliveries_tenant_id_security_event_id",
                table: "alert_deliveries",
                columns: new[] { "tenant_id", "security_event_id" });

            migrationBuilder.CreateIndex(
                name: "ix_installed_software_device_id_name",
                table: "installed_software",
                columns: new[] { "tenant_id", "device_id", "name" });

            migrationBuilder.CreateIndex(
                name: "ix_installed_software_name",
                table: "installed_software",
                columns: new[] { "tenant_id", "name" });

            migrationBuilder.CreateIndex(
                name: "ix_location_samples_device_id_captured_at",
                table: "location_samples",
                columns: new[] { "tenant_id", "device_id", "captured_at" });

            migrationBuilder.CreateIndex(
                name: "ix_location_samples_received_at",
                table: "location_samples",
                columns: new[] { "tenant_id", "received_at" });

            migrationBuilder.CreateIndex(
                name: "ix_location_samples_tenant_id_lost_mode_id",
                table: "location_samples",
                columns: new[] { "tenant_id", "lost_mode_id" });

            migrationBuilder.CreateIndex(
                name: "ix_lost_modes_device_id_created_at",
                table: "lost_modes",
                columns: new[] { "tenant_id", "device_id", "created_at" });

            foreach (var t in TenancyProtections.T1Tables) migrationBuilder.Sql(TenancyProtections.Protect(t));
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "alert_deliveries");

            migrationBuilder.DropTable(
                name: "installed_software");

            migrationBuilder.DropTable(
                name: "location_samples");

            migrationBuilder.DropTable(
                name: "alert_channels");

            migrationBuilder.DropTable(
                name: "lost_modes");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_security_events_tenant_id_id",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "location_enabled",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "software_inventory_enabled",
                table: "tenants");
        }
    }
}
