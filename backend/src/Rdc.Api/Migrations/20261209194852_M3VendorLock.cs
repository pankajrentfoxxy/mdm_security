using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class M3VendorLock : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "escrowed_secrets",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    @ref = table.Column<string>(name: "ref", type: "text", nullable: false),
                    wrapped = table.Column<byte[]>(type: "bytea", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    superseded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_escrowed_secrets", x => x.id);
                    table.CheckConstraint("ck_escrowed_secrets_kind", "kind IN ('bitlocker_recovery','bios_supervisor')");
                });

            migrationBuilder.CreateTable(
                name: "lock_kill_switch",
                columns: table => new
                {
                    seq = table.Column<int>(type: "integer", nullable: false),
                    active = table.Column<bool>(type: "boolean", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    set_by = table.Column<Guid>(type: "uuid", nullable: false),
                    set_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    statement = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lock_kill_switch", x => x.seq);
                });

            migrationBuilder.CreateTable(
                name: "unlock_codes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    lock_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    counter = table.Column<int>(type: "integer", nullable: false),
                    valid_hours = table.Column<int>(type: "integer", nullable: false),
                    issued_by = table.Column<Guid>(type: "uuid", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    issued_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    used_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_unlock_codes", x => x.id);
                    table.CheckConstraint("ck_unlock_codes_kind", "kind IN ('permanent','temporary','recovery')");
                });

            migrationBuilder.CreateTable(
                name: "vendor_locks",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reason_category = table.Column<string>(type: "text", nullable: false),
                    evidence_ref = table.Column<string>(type: "text", nullable: true),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    applied_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_by = table.Column<string>(type: "text", nullable: true),
                    next_counter = table.Column<int>(type: "integer", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_vendor_locks", x => x.id);
                    table.CheckConstraint("ck_vendor_locks_category", "reason_category IN ('non_payment','non_return','lost','stolen','contract_breach','other')");
                    table.ForeignKey(
                        name: "fk_vendor_locks_commands_tenant_id_id",
                        columns: x => new { x.tenant_id, x.id },
                        principalTable: "commands",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_escrowed_secrets_device_id_kind_ref",
                table: "escrowed_secrets",
                columns: new[] { "tenant_id", "device_id", "kind", "ref" },
                unique: true,
                filter: "superseded_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_unlock_codes_device_id_lock_id_kind_counter",
                table: "unlock_codes",
                columns: new[] { "tenant_id", "device_id", "lock_id", "kind", "counter" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_vendor_locks_device_id_created_at",
                table: "vendor_locks",
                columns: new[] { "tenant_id", "device_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_vendor_locks_tenant_id_id",
                table: "vendor_locks",
                columns: new[] { "tenant_id", "id" });

            foreach (var t in TenancyProtections.M3Tables) migrationBuilder.Sql(TenancyProtections.Protect(t));
            // Platform, append-only: each row is one signed kill-switch statement; the latest is served to every agent.
            migrationBuilder.Sql(DbProtections.M3AppendOnly);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "escrowed_secrets");

            migrationBuilder.DropTable(
                name: "lock_kill_switch");

            migrationBuilder.DropTable(
                name: "unlock_codes");

            migrationBuilder.DropTable(
                name: "vendor_locks");
        }
    }
}
