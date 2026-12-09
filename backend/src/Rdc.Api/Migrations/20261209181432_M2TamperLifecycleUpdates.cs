using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class M2TamperLifecycleUpdates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "offline_alert_days",
                table: "tenants",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "acknowledged_at",
                table: "security_events",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "acknowledged_by",
                table: "security_events",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "resolution_note",
                table: "security_events",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "resolved_at",
                table: "security_events",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "resolved_by",
                table: "security_events",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "pinned_agent_version",
                table: "devices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "update_ring",
                table: "devices",
                type: "text",
                nullable: false,
                defaultValue: "broad");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "requested_at",
                table: "decommission_records",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<string>(
                name: "status",
                table: "decommission_records",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "verifier_note",
                table: "decommission_records",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "agent_releases",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<string>(type: "text", nullable: false),
                    sha256 = table.Column<string>(type: "text", nullable: false),
                    size_bytes = table.Column<long>(type: "bigint", nullable: false),
                    object_key = table.Column<string>(type: "text", nullable: false),
                    ring = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    manifest = table.Column<string>(type: "jsonb", nullable: false),
                    rollback_manifest = table.Column<string>(type: "jsonb", nullable: true),
                    failure_count = table.Column<int>(type: "integer", nullable: false),
                    notes = table.Column<string>(type: "text", nullable: true),
                    created_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_releases", x => x.id);
                    table.CheckConstraint("ck_agent_releases_ring", "ring IN ('canary','pilot','broad')");
                    table.CheckConstraint("ck_agent_releases_status", "status IN ('active','paused','killed')");
                });

            migrationBuilder.CreateTable(
                name: "component_baselines",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    components = table.Column<string>(type: "jsonb", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    set_by = table.Column<Guid>(type: "uuid", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    set_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_alert_hash = table.Column<string>(type: "text", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_component_baselines", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agent_releases_version",
                table: "agent_releases",
                column: "version",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_component_baselines_device_id",
                table: "component_baselines",
                columns: new[] { "tenant_id", "device_id" },
                unique: true);

            // Decommission records from before M2 had no verification state.
            migrationBuilder.Sql("""
                UPDATE decommission_records SET status = CASE WHEN completed_at IS NULL THEN 'pending' ELSE 'completed' END,
                                                requested_at = COALESCE(completed_at, now());
                ALTER TABLE decommission_records ADD CONSTRAINT ck_decommission_records_status CHECK (status IN ('pending','completed','rejected'));
                """);
            foreach (var t in TenancyProtections.M2Tables) migrationBuilder.Sql(TenancyProtections.Protect(t));
            // Platform table: every tenant's agents read it; failure counts are written from agent reports. No DELETE.
            migrationBuilder.Sql("""
                DO $$ BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app') THEN GRANT SELECT, INSERT, UPDATE ON agent_releases TO rdc_app; END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE decommission_records DROP CONSTRAINT IF EXISTS ck_decommission_records_status;");
            migrationBuilder.DropTable(
                name: "agent_releases");

            migrationBuilder.DropTable(
                name: "component_baselines");

            migrationBuilder.DropColumn(
                name: "offline_alert_days",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "acknowledged_at",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "acknowledged_by",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "resolution_note",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "resolved_at",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "resolved_by",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "pinned_agent_version",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "update_ring",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "requested_at",
                table: "decommission_records");

            migrationBuilder.DropColumn(
                name: "status",
                table: "decommission_records");

            migrationBuilder.DropColumn(
                name: "verifier_note",
                table: "decommission_records");
        }
    }
}
