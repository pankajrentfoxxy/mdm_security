using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class RemoteWipe : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "wipes",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    device_id = table.Column<Guid>(type: "uuid", nullable: false),
                    contract_id = table.Column<Guid>(type: "uuid", nullable: true),
                    enrollment_id = table.Column<Guid>(type: "uuid", nullable: false),
                    legal_reference = table.Column<string>(type: "text", nullable: false),
                    safeguard_override = table.Column<string>(type: "text", nullable: true),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    verified_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    verified_by = table.Column<Guid>(type: "uuid", nullable: true),
                    verification_method = table.Column<string>(type: "text", nullable: true),
                    evidence_ref = table.Column<string>(type: "text", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_wipes", x => x.id);
                    table.CheckConstraint("ck_wipes_legal_reference", "char_length(btrim(legal_reference)) >= 5");
                    table.CheckConstraint("ck_wipes_verifier_not_requester", "verified_by IS NULL OR verified_by <> requested_by");
                    table.ForeignKey(
                        name: "fk_wipes_commands_tenant_id_id",
                        columns: x => new { x.tenant_id, x.id },
                        principalTable: "commands",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_wipes_device_id_created_at",
                table: "wipes",
                columns: new[] { "tenant_id", "device_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_wipes_tenant_id_id",
                table: "wipes",
                columns: new[] { "tenant_id", "id" });

            foreach (var t in TenancyProtections.WipeTables) migrationBuilder.Sql(TenancyProtections.Protect(t));
            migrationBuilder.Sql(TenancyProtections.WipeNeedsTwoApprovers);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS rdc_wipe_needs_two_approvers() CASCADE;");
            migrationBuilder.DropTable(
                name: "wipes");
        }
    }
}
