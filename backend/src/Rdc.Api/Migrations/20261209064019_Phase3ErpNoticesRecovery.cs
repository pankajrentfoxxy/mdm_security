using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class Phase3ErpNoticesRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_notices_notice_template_template_id",
                table: "notices");

            migrationBuilder.DropIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "overdue_case_at",
                table: "rental_contracts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "overdue_case_status",
                table: "rental_contracts",
                type: "text",
                nullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "template_id",
                table: "notices",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "category",
                table: "notices",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "support_contact",
                table: "notices",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "template_version",
                table: "notices",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "approved_at",
                table: "notice_templates",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "retired_at",
                table: "notice_templates",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "device_id",
                table: "erp_event_outbox",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_attempt_at",
                table: "erp_event_outbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "next_attempt_at",
                table: "erp_event_inbox",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "outcome",
                table: "erp_event_inbox",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "break_glass_activations",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    roles = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    approved_by = table.Column<Guid>(type: "uuid", nullable: true),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ended_by = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_break_glass_activations", x => x.id);
                    table.CheckConstraint("ck_break_glass_two_admins", "approved_by IS NULL OR approved_by <> requested_by");
                });

            migrationBuilder.CreateTable(
                name: "erp_reconciliation_mismatches",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    asset_id = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    crm_value = table.Column<string>(type: "text", nullable: true),
                    rdc_value = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    detected_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    reviewed_by = table.Column<Guid>(type: "uuid", nullable: true),
                    reviewed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    review_note = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_erp_reconciliation_mismatches", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "erp_reconciliation_runs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    @checked = table.Column<int>(name: "checked", type: "integer", nullable: false),
                    mismatches = table.Column<int>(type: "integer", nullable: false),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_erp_reconciliation_runs", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates",
                columns: new[] { "name", "version" },
                unique: true,
                filter: "version > 0");

            migrationBuilder.CreateIndex(
                name: "ix_erp_event_outbox_device_id_type",
                table: "erp_event_outbox",
                columns: new[] { "device_id", "type" });

            migrationBuilder.CreateIndex(
                name: "ix_break_glass_activations_user_id",
                table: "break_glass_activations",
                column: "user_id",
                unique: true,
                filter: "status IN ('pending', 'active')");

            migrationBuilder.CreateIndex(
                name: "ix_erp_reconciliation_mismatches_asset_id_kind",
                table: "erp_reconciliation_mismatches",
                columns: new[] { "asset_id", "kind" },
                unique: true,
                filter: "status = 'open'");

            migrationBuilder.AddForeignKey(
                name: "fk_notices_notice_template_template_id",
                table: "notices",
                column: "template_id",
                principalTable: "notice_templates",
                principalColumn: "id");

            // No default privileges (DbProtections): grant the new tables to the application role explicitly.
            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'rdc_app') THEN
                        GRANT SELECT, INSERT, UPDATE ON break_glass_activations, erp_reconciliation_mismatches, erp_reconciliation_runs TO rdc_app;
                    END IF;
                END $$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_notices_notice_template_template_id",
                table: "notices");

            migrationBuilder.DropTable(
                name: "break_glass_activations");

            migrationBuilder.DropTable(
                name: "erp_reconciliation_mismatches");

            migrationBuilder.DropTable(
                name: "erp_reconciliation_runs");

            migrationBuilder.DropIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates");

            migrationBuilder.DropIndex(
                name: "ix_erp_event_outbox_device_id_type",
                table: "erp_event_outbox");

            migrationBuilder.DropColumn(
                name: "overdue_case_at",
                table: "rental_contracts");

            migrationBuilder.DropColumn(
                name: "overdue_case_status",
                table: "rental_contracts");

            migrationBuilder.DropColumn(
                name: "category",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "support_contact",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "template_version",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "approved_at",
                table: "notice_templates");

            migrationBuilder.DropColumn(
                name: "retired_at",
                table: "notice_templates");

            migrationBuilder.DropColumn(
                name: "device_id",
                table: "erp_event_outbox");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                table: "erp_event_outbox");

            migrationBuilder.DropColumn(
                name: "next_attempt_at",
                table: "erp_event_inbox");

            migrationBuilder.DropColumn(
                name: "outcome",
                table: "erp_event_inbox");

            migrationBuilder.AlterColumn<Guid>(
                name: "template_id",
                table: "notices",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates",
                columns: new[] { "name", "version" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_notices_notice_template_template_id",
                table: "notices",
                column: "template_id",
                principalTable: "notice_templates",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
