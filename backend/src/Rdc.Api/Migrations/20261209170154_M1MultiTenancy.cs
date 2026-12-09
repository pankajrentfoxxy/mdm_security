using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class M1MultiTenancy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(TenancyProtections.Preconditions);

            migrationBuilder.DropForeignKey(
                name: "fk_assignments_device_device_id",
                table: "assignments");

            migrationBuilder.DropForeignKey(
                name: "fk_command_transitions_commands_command_id",
                table: "command_transitions");

            migrationBuilder.DropForeignKey(
                name: "fk_decommission_records_device_device_id",
                table: "decommission_records");

            migrationBuilder.DropForeignKey(
                name: "fk_devices_hardware_revision_hardware_revision_id",
                table: "devices");

            migrationBuilder.DropForeignKey(
                name: "fk_enrollments_enrollment_token_enrollment_token_id",
                table: "enrollments");

            migrationBuilder.DropForeignKey(
                name: "fk_notices_notice_template_template_id",
                table: "notices");

            migrationBuilder.DropForeignKey(
                name: "fk_recovery_case_notes_recovery_cases_case_id",
                table: "recovery_case_notes");

            migrationBuilder.DropForeignKey(
                name: "fk_rental_contracts_customers_customer_id",
                table: "rental_contracts");

            migrationBuilder.DropForeignKey(
                name: "fk_role_assignments_user_user_id",
                table: "role_assignments");

            migrationBuilder.DropIndex(
                name: "ix_users_idp_subject",
                table: "users");

            migrationBuilder.DropIndex(
                name: "ix_security_events_agent_event_id",
                table: "security_events");

            migrationBuilder.DropIndex(
                name: "ix_security_events_device_id_created_at",
                table: "security_events");

            migrationBuilder.DropIndex(
                name: "ix_security_events_status_type",
                table: "security_events");

            migrationBuilder.DropIndex(
                name: "ux_role_assignments_one_open_grant",
                table: "role_assignments");

            migrationBuilder.DropIndex(
                name: "ix_rental_contracts_customer_id",
                table: "rental_contracts");

            migrationBuilder.DropIndex(
                name: "ix_rental_contracts_erp_contract_id",
                table: "rental_contracts");

            migrationBuilder.DropIndex(
                name: "ix_recovery_cases_device_id",
                table: "recovery_cases");

            migrationBuilder.DropIndex(
                name: "ix_recovery_cases_status_created_at",
                table: "recovery_cases");

            migrationBuilder.DropIndex(
                name: "ix_recovery_case_notes_case_id_created_at",
                table: "recovery_case_notes");

            migrationBuilder.DropIndex(
                name: "ix_policies_name_version",
                table: "policies");

            migrationBuilder.DropIndex(
                name: "ix_policies_scope_scope_target_id_status",
                table: "policies");

            migrationBuilder.DropIndex(
                name: "ix_outbox_messages_created_at",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "ix_notices_command_id",
                table: "notices");

            migrationBuilder.DropIndex(
                name: "ix_notices_template_id",
                table: "notices");

            migrationBuilder.DropIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates");

            migrationBuilder.DropIndex(
                name: "ix_inventory_snapshots_device_id_captured_at",
                table: "inventory_snapshots");

            migrationBuilder.DropIndex(
                name: "ix_idempotency_records_created_at",
                table: "idempotency_records");

            migrationBuilder.DropIndex(
                name: "ix_hardware_revisions_manufacturer_model_sku",
                table: "hardware_revisions");

            migrationBuilder.DropIndex(
                name: "ix_erp_reconciliation_mismatches_asset_id_kind",
                table: "erp_reconciliation_mismatches");

            migrationBuilder.DropIndex(
                name: "ix_erp_event_outbox_device_id_type",
                table: "erp_event_outbox");

            migrationBuilder.DropIndex(
                name: "ix_erp_event_outbox_status",
                table: "erp_event_outbox");

            migrationBuilder.DropIndex(
                name: "ix_erp_event_inbox_status",
                table: "erp_event_inbox");

            migrationBuilder.DropIndex(
                name: "ix_enrollments_cert_thumbprint",
                table: "enrollments");

            migrationBuilder.DropIndex(
                name: "ix_enrollments_enrollment_token_id",
                table: "enrollments");

            migrationBuilder.DropIndex(
                name: "ux_enrollments_one_active_per_device",
                table: "enrollments");

            migrationBuilder.DropIndex(
                name: "ix_enrollment_tokens_device_id",
                table: "enrollment_tokens");

            migrationBuilder.DropIndex(
                name: "ix_enrollment_tokens_token_hash",
                table: "enrollment_tokens");

            migrationBuilder.DropIndex(
                name: "ix_devices_hardware_revision_id",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_devices_presence_lifecycle_state",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_devices_rentfoxxy_asset_id",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_devices_serial_number",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_decommission_records_device_id",
                table: "decommission_records");

            migrationBuilder.DropIndex(
                name: "ix_customers_erp_customer_id",
                table: "customers");

            migrationBuilder.DropIndex(
                name: "ix_commands_correlation_id",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_commands_device_id_state",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_commands_expires_at",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_commands_nonce",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_command_transitions_command_id_at",
                table: "command_transitions");

            migrationBuilder.DropIndex(
                name: "ix_break_glass_activations_user_id",
                table: "break_glass_activations");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_actor_id",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_correlation_id",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_hash",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_occurred_at",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_prev_hash",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_seq",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_target_type_target_id",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_assignments_contract_id",
                table: "assignments");

            migrationBuilder.DropIndex(
                name: "ux_assignments_one_active_per_device",
                table: "assignments");

            migrationBuilder.DropIndex(
                name: "ix_approvals_command_id_approver_id",
                table: "approvals");

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "users",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "security_events",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "role_assignments",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "rental_contracts",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "recovery_cases",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "recovery_case_notes",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "policies",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "outbox_messages",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "notices",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "notice_templates",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "inventory_snapshots",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "idempotency_records",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "heartbeats",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "hardware_revisions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "erp_reconciliation_runs",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "erp_reconciliation_mismatches",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "erp_event_outbox",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "erp_event_inbox",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "enrollments",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "enrollment_tokens",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "devices",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "decommission_records",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "customers",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "commands",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "command_transitions",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "break_glass_activations",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "support_grant_id",
                table: "audit_events",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "audit_events",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "assignments",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddColumn<Guid>(
                name: "tenant_id",
                table: "approvals",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid(TenancyProtections.RentFoxxyTenantId));

            migrationBuilder.AddUniqueConstraint(
                name: "ak_users_tenant_id_id",
                table: "users",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_recovery_cases_tenant_id_id",
                table: "recovery_cases",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_notice_templates_tenant_id_id",
                table: "notice_templates",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_hardware_revisions_tenant_id_id",
                table: "hardware_revisions",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_enrollment_tokens_tenant_id_id",
                table: "enrollment_tokens",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_devices_tenant_id_id",
                table: "devices",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_customers_tenant_id_id",
                table: "customers",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.AddUniqueConstraint(
                name: "ak_commands_tenant_id_id",
                table: "commands",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.CreateTable(
                name: "local_credentials",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false),
                    email = table.Column<string>(type: "text", nullable: false),
                    password_hash = table.Column<string>(type: "text", nullable: true),
                    totp_secret_wrapped = table.Column<byte[]>(type: "bytea", nullable: true),
                    totp_confirmed = table.Column<bool>(type: "boolean", nullable: false),
                    last_totp_step = table.Column<long>(type: "bigint", nullable: false),
                    setup_token_hash = table.Column<string>(type: "text", nullable: true),
                    setup_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    failed_attempts = table.Column<int>(type: "integer", nullable: false),
                    lockouts = table.Column<int>(type: "integer", nullable: false),
                    locked_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_local_credentials", x => x.id);
                    table.ForeignKey(
                        name: "fk_local_credentials_users_tenant_id_user_id",
                        columns: x => new { x.tenant_id, x.user_id },
                        principalTable: "users",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "support_grants",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    target_tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    requested_by = table.Column<Guid>(type: "uuid", nullable: false),
                    requested_by_email = table.Column<string>(type: "text", nullable: false),
                    reason = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_by = table.Column<Guid>(type: "uuid", nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_support_grants", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "tenants",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    slug = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    legal_name = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: false),
                    registration_no = table.Column<string>(type: "text", nullable: true),
                    gstin = table.Column<string>(type: "text", nullable: true),
                    kyc_status = table.Column<string>(type: "text", nullable: false),
                    plan = table.Column<string>(type: "text", nullable: false),
                    device_quota = table.Column<int>(type: "integer", nullable: false),
                    feature_flags = table.Column<string>(type: "jsonb", nullable: false),
                    region = table.Column<string>(type: "text", nullable: false),
                    branding = table.Column<string>(type: "jsonb", nullable: false),
                    support_contact = table.Column<string>(type: "text", nullable: true),
                    devicesure_org_id = table.Column<Guid>(type: "uuid", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    suspended_reason = table.Column<string>(type: "text", nullable: true),
                    is_platform = table.Column<bool>(type: "boolean", nullable: false),
                    device_ca_certificate_pem = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_tenants", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "identity_providers",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    owner_tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    issuer = table.Column<string>(type: "text", nullable: false),
                    audience = table.Column<string>(type: "text", nullable: false),
                    display_name = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_identity_providers", x => x.id);
                    table.ForeignKey(
                        name: "fk_identity_providers_tenant_owner_tenant_id",
                        column: x => x.owner_tenant_id,
                        principalTable: "tenants",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_users_idp_subject",
                table: "users",
                columns: new[] { "tenant_id", "idp_subject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_security_events_agent_event_id",
                table: "security_events",
                columns: new[] { "tenant_id", "agent_event_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_security_events_device_id_created_at",
                table: "security_events",
                columns: new[] { "tenant_id", "device_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_security_events_status_type",
                table: "security_events",
                columns: new[] { "tenant_id", "status", "type" });

            migrationBuilder.CreateIndex(
                name: "ux_role_assignments_one_open_grant",
                table: "role_assignments",
                columns: new[] { "tenant_id", "user_id", "role" },
                unique: true,
                filter: "revoked_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_rental_contracts_erp_contract_id",
                table: "rental_contracts",
                columns: new[] { "tenant_id", "erp_contract_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_rental_contracts_tenant_id_customer_id",
                table: "rental_contracts",
                columns: new[] { "tenant_id", "customer_id" });

            migrationBuilder.CreateIndex(
                name: "ix_recovery_cases_device_id",
                table: "recovery_cases",
                columns: new[] { "tenant_id", "device_id" });

            migrationBuilder.CreateIndex(
                name: "ix_recovery_cases_status_created_at",
                table: "recovery_cases",
                columns: new[] { "tenant_id", "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_recovery_case_notes_case_id_created_at",
                table: "recovery_case_notes",
                columns: new[] { "tenant_id", "case_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_policies_name_version",
                table: "policies",
                columns: new[] { "tenant_id", "name", "version" },
                unique: true,
                filter: "version > 0");

            migrationBuilder.CreateIndex(
                name: "ix_policies_scope_scope_target_id_status",
                table: "policies",
                columns: new[] { "tenant_id", "scope", "scope_target_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_created_at",
                table: "outbox_messages",
                columns: new[] { "tenant_id", "created_at" },
                filter: "published_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_notices_command_id",
                table: "notices",
                columns: new[] { "tenant_id", "command_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_notices_tenant_id_template_id",
                table: "notices",
                columns: new[] { "tenant_id", "template_id" });

            migrationBuilder.CreateIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates",
                columns: new[] { "tenant_id", "name", "version" },
                unique: true,
                filter: "version > 0");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_snapshots_device_id_captured_at",
                table: "inventory_snapshots",
                columns: new[] { "tenant_id", "device_id", "captured_at" });

            migrationBuilder.CreateIndex(
                name: "ix_idempotency_records_created_at",
                table: "idempotency_records",
                columns: new[] { "tenant_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_hardware_revisions_manufacturer_model_sku",
                table: "hardware_revisions",
                columns: new[] { "tenant_id", "manufacturer", "model", "sku" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_erp_reconciliation_mismatches_asset_id_kind",
                table: "erp_reconciliation_mismatches",
                columns: new[] { "tenant_id", "asset_id", "kind" },
                unique: true,
                filter: "status = 'open'");

            migrationBuilder.CreateIndex(
                name: "ix_erp_event_outbox_device_id_type",
                table: "erp_event_outbox",
                columns: new[] { "tenant_id", "device_id", "type" });

            migrationBuilder.CreateIndex(
                name: "ix_erp_event_outbox_status",
                table: "erp_event_outbox",
                columns: new[] { "tenant_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_erp_event_inbox_status",
                table: "erp_event_inbox",
                columns: new[] { "tenant_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_enrollments_cert_thumbprint",
                table: "enrollments",
                columns: new[] { "tenant_id", "cert_thumbprint" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_enrollments_tenant_id_enrollment_token_id",
                table: "enrollments",
                columns: new[] { "tenant_id", "enrollment_token_id" });

            migrationBuilder.CreateIndex(
                name: "ux_enrollments_one_active_per_device",
                table: "enrollments",
                columns: new[] { "tenant_id", "device_id" },
                unique: true,
                filter: "status = 'active'");

            migrationBuilder.CreateIndex(
                name: "ix_enrollment_tokens_device_id",
                table: "enrollment_tokens",
                columns: new[] { "tenant_id", "device_id" });

            migrationBuilder.CreateIndex(
                name: "ix_enrollment_tokens_token_hash",
                table: "enrollment_tokens",
                columns: new[] { "tenant_id", "token_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_devices_presence_lifecycle_state",
                table: "devices",
                columns: new[] { "tenant_id", "presence", "lifecycle_state" });

            migrationBuilder.CreateIndex(
                name: "ix_devices_rentfoxxy_asset_id",
                table: "devices",
                columns: new[] { "tenant_id", "rentfoxxy_asset_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_devices_serial_number",
                table: "devices",
                columns: new[] { "tenant_id", "serial_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_devices_tenant_id_hardware_revision_id",
                table: "devices",
                columns: new[] { "tenant_id", "hardware_revision_id" });

            migrationBuilder.CreateIndex(
                name: "ix_decommission_records_tenant_id_device_id",
                table: "decommission_records",
                columns: new[] { "tenant_id", "device_id" });

            migrationBuilder.CreateIndex(
                name: "ix_customers_erp_customer_id",
                table: "customers",
                columns: new[] { "tenant_id", "erp_customer_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_commands_correlation_id",
                table: "commands",
                columns: new[] { "tenant_id", "correlation_id" });

            migrationBuilder.CreateIndex(
                name: "ix_commands_device_id_state",
                table: "commands",
                columns: new[] { "tenant_id", "device_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_commands_expires_at",
                table: "commands",
                columns: new[] { "tenant_id", "expires_at" },
                filter: "state NOT IN ('executed','failed','expired','rejected','cancelled')");

            migrationBuilder.CreateIndex(
                name: "ix_commands_nonce",
                table: "commands",
                columns: new[] { "tenant_id", "nonce" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_command_transitions_command_id_at",
                table: "command_transitions",
                columns: new[] { "tenant_id", "command_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_break_glass_activations_user_id",
                table: "break_glass_activations",
                columns: new[] { "tenant_id", "user_id" },
                unique: true,
                filter: "status IN ('pending', 'active')");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_actor_id",
                table: "audit_events",
                columns: new[] { "tenant_id", "actor_id" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_correlation_id",
                table: "audit_events",
                columns: new[] { "tenant_id", "correlation_id" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_hash",
                table: "audit_events",
                columns: new[] { "tenant_id", "hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_occurred_at",
                table: "audit_events",
                columns: new[] { "tenant_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_prev_hash",
                table: "audit_events",
                columns: new[] { "tenant_id", "prev_hash" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_seq",
                table: "audit_events",
                columns: new[] { "tenant_id", "seq" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_target_type_target_id",
                table: "audit_events",
                columns: new[] { "tenant_id", "target_type", "target_id" });

            migrationBuilder.CreateIndex(
                name: "ix_assignments_contract_id",
                table: "assignments",
                columns: new[] { "tenant_id", "contract_id" });

            migrationBuilder.CreateIndex(
                name: "ux_assignments_one_active_per_device",
                table: "assignments",
                columns: new[] { "tenant_id", "device_id" },
                unique: true,
                filter: "status = 'active'");

            migrationBuilder.CreateIndex(
                name: "ix_approvals_command_id_approver_id",
                table: "approvals",
                columns: new[] { "tenant_id", "command_id", "approver_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_identity_providers_issuer",
                table: "identity_providers",
                column: "issuer",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_identity_providers_owner_tenant_id",
                table: "identity_providers",
                column: "owner_tenant_id");

            migrationBuilder.CreateIndex(
                name: "ix_local_credentials_email",
                table: "local_credentials",
                columns: new[] { "tenant_id", "email" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_local_credentials_setup_token_hash",
                table: "local_credentials",
                columns: new[] { "tenant_id", "setup_token_hash" },
                unique: true,
                filter: "setup_token_hash IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_local_credentials_user_id",
                table: "local_credentials",
                columns: new[] { "tenant_id", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_support_grants_requested_by",
                table: "support_grants",
                column: "requested_by");

            migrationBuilder.CreateIndex(
                name: "ix_support_grants_target_tenant_id_status",
                table: "support_grants",
                columns: new[] { "target_tenant_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_tenants_devicesure_org_id",
                table: "tenants",
                column: "devicesure_org_id",
                unique: true,
                filter: "devicesure_org_id IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "ix_tenants_slug",
                table: "tenants",
                column: "slug",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_assignments_devices_tenant_id_device_id",
                table: "assignments",
                columns: new[] { "tenant_id", "device_id" },
                principalTable: "devices",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_command_transitions_commands_tenant_id_command_id",
                table: "command_transitions",
                columns: new[] { "tenant_id", "command_id" },
                principalTable: "commands",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_decommission_records_devices_tenant_id_device_id",
                table: "decommission_records",
                columns: new[] { "tenant_id", "device_id" },
                principalTable: "devices",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_devices_hardware_revisions_tenant_id_hardware_revision_id",
                table: "devices",
                columns: new[] { "tenant_id", "hardware_revision_id" },
                principalTable: "hardware_revisions",
                principalColumns: new[] { "tenant_id", "id" });

            migrationBuilder.AddForeignKey(
                name: "fk_enrollments_enrollment_tokens_tenant_id_enrollment_token_id",
                table: "enrollments",
                columns: new[] { "tenant_id", "enrollment_token_id" },
                principalTable: "enrollment_tokens",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_notices_notice_templates_tenant_id_template_id",
                table: "notices",
                columns: new[] { "tenant_id", "template_id" },
                principalTable: "notice_templates",
                principalColumns: new[] { "tenant_id", "id" });

            migrationBuilder.AddForeignKey(
                name: "fk_recovery_case_notes_recovery_cases_tenant_id_case_id",
                table: "recovery_case_notes",
                columns: new[] { "tenant_id", "case_id" },
                principalTable: "recovery_cases",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_rental_contracts_customers_tenant_id_customer_id",
                table: "rental_contracts",
                columns: new[] { "tenant_id", "customer_id" },
                principalTable: "customers",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_role_assignments_users_tenant_id_user_id",
                table: "role_assignments",
                columns: new[] { "tenant_id", "user_id" },
                principalTable: "users",
                principalColumns: new[] { "tenant_id", "id" },
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.Sql(TenancyProtections.Up);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(TenancyProtections.Down);

            migrationBuilder.DropForeignKey(
                name: "fk_assignments_devices_tenant_id_device_id",
                table: "assignments");

            migrationBuilder.DropForeignKey(
                name: "fk_command_transitions_commands_tenant_id_command_id",
                table: "command_transitions");

            migrationBuilder.DropForeignKey(
                name: "fk_decommission_records_devices_tenant_id_device_id",
                table: "decommission_records");

            migrationBuilder.DropForeignKey(
                name: "fk_devices_hardware_revisions_tenant_id_hardware_revision_id",
                table: "devices");

            migrationBuilder.DropForeignKey(
                name: "fk_enrollments_enrollment_tokens_tenant_id_enrollment_token_id",
                table: "enrollments");

            migrationBuilder.DropForeignKey(
                name: "fk_notices_notice_templates_tenant_id_template_id",
                table: "notices");

            migrationBuilder.DropForeignKey(
                name: "fk_recovery_case_notes_recovery_cases_tenant_id_case_id",
                table: "recovery_case_notes");

            migrationBuilder.DropForeignKey(
                name: "fk_rental_contracts_customers_tenant_id_customer_id",
                table: "rental_contracts");

            migrationBuilder.DropForeignKey(
                name: "fk_role_assignments_users_tenant_id_user_id",
                table: "role_assignments");

            migrationBuilder.DropTable(
                name: "identity_providers");

            migrationBuilder.DropTable(
                name: "local_credentials");

            migrationBuilder.DropTable(
                name: "support_grants");

            migrationBuilder.DropTable(
                name: "tenants");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_users_tenant_id_id",
                table: "users");

            migrationBuilder.DropIndex(
                name: "ix_users_idp_subject",
                table: "users");

            migrationBuilder.DropIndex(
                name: "ix_security_events_agent_event_id",
                table: "security_events");

            migrationBuilder.DropIndex(
                name: "ix_security_events_device_id_created_at",
                table: "security_events");

            migrationBuilder.DropIndex(
                name: "ix_security_events_status_type",
                table: "security_events");

            migrationBuilder.DropIndex(
                name: "ux_role_assignments_one_open_grant",
                table: "role_assignments");

            migrationBuilder.DropIndex(
                name: "ix_rental_contracts_erp_contract_id",
                table: "rental_contracts");

            migrationBuilder.DropIndex(
                name: "ix_rental_contracts_tenant_id_customer_id",
                table: "rental_contracts");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_recovery_cases_tenant_id_id",
                table: "recovery_cases");

            migrationBuilder.DropIndex(
                name: "ix_recovery_cases_device_id",
                table: "recovery_cases");

            migrationBuilder.DropIndex(
                name: "ix_recovery_cases_status_created_at",
                table: "recovery_cases");

            migrationBuilder.DropIndex(
                name: "ix_recovery_case_notes_case_id_created_at",
                table: "recovery_case_notes");

            migrationBuilder.DropIndex(
                name: "ix_policies_name_version",
                table: "policies");

            migrationBuilder.DropIndex(
                name: "ix_policies_scope_scope_target_id_status",
                table: "policies");

            migrationBuilder.DropIndex(
                name: "ix_outbox_messages_created_at",
                table: "outbox_messages");

            migrationBuilder.DropIndex(
                name: "ix_notices_command_id",
                table: "notices");

            migrationBuilder.DropIndex(
                name: "ix_notices_tenant_id_template_id",
                table: "notices");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_notice_templates_tenant_id_id",
                table: "notice_templates");

            migrationBuilder.DropIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates");

            migrationBuilder.DropIndex(
                name: "ix_inventory_snapshots_device_id_captured_at",
                table: "inventory_snapshots");

            migrationBuilder.DropIndex(
                name: "ix_idempotency_records_created_at",
                table: "idempotency_records");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_hardware_revisions_tenant_id_id",
                table: "hardware_revisions");

            migrationBuilder.DropIndex(
                name: "ix_hardware_revisions_manufacturer_model_sku",
                table: "hardware_revisions");

            migrationBuilder.DropIndex(
                name: "ix_erp_reconciliation_mismatches_asset_id_kind",
                table: "erp_reconciliation_mismatches");

            migrationBuilder.DropIndex(
                name: "ix_erp_event_outbox_device_id_type",
                table: "erp_event_outbox");

            migrationBuilder.DropIndex(
                name: "ix_erp_event_outbox_status",
                table: "erp_event_outbox");

            migrationBuilder.DropIndex(
                name: "ix_erp_event_inbox_status",
                table: "erp_event_inbox");

            migrationBuilder.DropIndex(
                name: "ix_enrollments_cert_thumbprint",
                table: "enrollments");

            migrationBuilder.DropIndex(
                name: "ix_enrollments_tenant_id_enrollment_token_id",
                table: "enrollments");

            migrationBuilder.DropIndex(
                name: "ux_enrollments_one_active_per_device",
                table: "enrollments");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_enrollment_tokens_tenant_id_id",
                table: "enrollment_tokens");

            migrationBuilder.DropIndex(
                name: "ix_enrollment_tokens_device_id",
                table: "enrollment_tokens");

            migrationBuilder.DropIndex(
                name: "ix_enrollment_tokens_token_hash",
                table: "enrollment_tokens");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_devices_tenant_id_id",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_devices_presence_lifecycle_state",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_devices_rentfoxxy_asset_id",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_devices_serial_number",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_devices_tenant_id_hardware_revision_id",
                table: "devices");

            migrationBuilder.DropIndex(
                name: "ix_decommission_records_tenant_id_device_id",
                table: "decommission_records");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_customers_tenant_id_id",
                table: "customers");

            migrationBuilder.DropIndex(
                name: "ix_customers_erp_customer_id",
                table: "customers");

            migrationBuilder.DropUniqueConstraint(
                name: "ak_commands_tenant_id_id",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_commands_correlation_id",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_commands_device_id_state",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_commands_expires_at",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_commands_nonce",
                table: "commands");

            migrationBuilder.DropIndex(
                name: "ix_command_transitions_command_id_at",
                table: "command_transitions");

            migrationBuilder.DropIndex(
                name: "ix_break_glass_activations_user_id",
                table: "break_glass_activations");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_actor_id",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_correlation_id",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_hash",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_occurred_at",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_prev_hash",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_seq",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_audit_events_target_type_target_id",
                table: "audit_events");

            migrationBuilder.DropIndex(
                name: "ix_assignments_contract_id",
                table: "assignments");

            migrationBuilder.DropIndex(
                name: "ux_assignments_one_active_per_device",
                table: "assignments");

            migrationBuilder.DropIndex(
                name: "ix_approvals_command_id_approver_id",
                table: "approvals");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "users");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "security_events");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "role_assignments");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "rental_contracts");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "recovery_cases");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "recovery_case_notes");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "policies");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "notices");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "notice_templates");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "inventory_snapshots");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "idempotency_records");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "heartbeats");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "hardware_revisions");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "erp_reconciliation_runs");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "erp_reconciliation_mismatches");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "erp_event_outbox");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "erp_event_inbox");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "enrollments");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "enrollment_tokens");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "devices");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "decommission_records");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "customers");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "commands");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "command_transitions");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "break_glass_activations");

            migrationBuilder.DropColumn(
                name: "support_grant_id",
                table: "audit_events");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "audit_events");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "assignments");

            migrationBuilder.DropColumn(
                name: "tenant_id",
                table: "approvals");

            migrationBuilder.CreateIndex(
                name: "ix_users_idp_subject",
                table: "users",
                column: "idp_subject",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_security_events_agent_event_id",
                table: "security_events",
                column: "agent_event_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_security_events_device_id_created_at",
                table: "security_events",
                columns: new[] { "device_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_security_events_status_type",
                table: "security_events",
                columns: new[] { "status", "type" });

            migrationBuilder.CreateIndex(
                name: "ux_role_assignments_one_open_grant",
                table: "role_assignments",
                columns: new[] { "user_id", "role" },
                unique: true,
                filter: "revoked_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_rental_contracts_customer_id",
                table: "rental_contracts",
                column: "customer_id");

            migrationBuilder.CreateIndex(
                name: "ix_rental_contracts_erp_contract_id",
                table: "rental_contracts",
                column: "erp_contract_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_recovery_cases_device_id",
                table: "recovery_cases",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_recovery_cases_status_created_at",
                table: "recovery_cases",
                columns: new[] { "status", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_recovery_case_notes_case_id_created_at",
                table: "recovery_case_notes",
                columns: new[] { "case_id", "created_at" });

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

            migrationBuilder.CreateIndex(
                name: "ix_outbox_messages_created_at",
                table: "outbox_messages",
                column: "created_at",
                filter: "published_at IS NULL");

            migrationBuilder.CreateIndex(
                name: "ix_notices_command_id",
                table: "notices",
                column: "command_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_notices_template_id",
                table: "notices",
                column: "template_id");

            migrationBuilder.CreateIndex(
                name: "ix_notice_templates_name_version",
                table: "notice_templates",
                columns: new[] { "name", "version" },
                unique: true,
                filter: "version > 0");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_snapshots_device_id_captured_at",
                table: "inventory_snapshots",
                columns: new[] { "device_id", "captured_at" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "ix_idempotency_records_created_at",
                table: "idempotency_records",
                column: "created_at");

            migrationBuilder.CreateIndex(
                name: "ix_hardware_revisions_manufacturer_model_sku",
                table: "hardware_revisions",
                columns: new[] { "manufacturer", "model", "sku" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_erp_reconciliation_mismatches_asset_id_kind",
                table: "erp_reconciliation_mismatches",
                columns: new[] { "asset_id", "kind" },
                unique: true,
                filter: "status = 'open'");

            migrationBuilder.CreateIndex(
                name: "ix_erp_event_outbox_device_id_type",
                table: "erp_event_outbox",
                columns: new[] { "device_id", "type" });

            migrationBuilder.CreateIndex(
                name: "ix_erp_event_outbox_status",
                table: "erp_event_outbox",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_erp_event_inbox_status",
                table: "erp_event_inbox",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_enrollments_cert_thumbprint",
                table: "enrollments",
                column: "cert_thumbprint",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_enrollments_enrollment_token_id",
                table: "enrollments",
                column: "enrollment_token_id");

            migrationBuilder.CreateIndex(
                name: "ux_enrollments_one_active_per_device",
                table: "enrollments",
                column: "device_id",
                unique: true,
                filter: "status = 'active'");

            migrationBuilder.CreateIndex(
                name: "ix_enrollment_tokens_device_id",
                table: "enrollment_tokens",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_enrollment_tokens_token_hash",
                table: "enrollment_tokens",
                column: "token_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_devices_hardware_revision_id",
                table: "devices",
                column: "hardware_revision_id");

            migrationBuilder.CreateIndex(
                name: "ix_devices_presence_lifecycle_state",
                table: "devices",
                columns: new[] { "presence", "lifecycle_state" });

            migrationBuilder.CreateIndex(
                name: "ix_devices_rentfoxxy_asset_id",
                table: "devices",
                column: "rentfoxxy_asset_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_devices_serial_number",
                table: "devices",
                column: "serial_number",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_decommission_records_device_id",
                table: "decommission_records",
                column: "device_id");

            migrationBuilder.CreateIndex(
                name: "ix_customers_erp_customer_id",
                table: "customers",
                column: "erp_customer_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_commands_correlation_id",
                table: "commands",
                column: "correlation_id");

            migrationBuilder.CreateIndex(
                name: "ix_commands_device_id_state",
                table: "commands",
                columns: new[] { "device_id", "state" });

            migrationBuilder.CreateIndex(
                name: "ix_commands_expires_at",
                table: "commands",
                column: "expires_at",
                filter: "state NOT IN ('executed','failed','expired','rejected','cancelled')");

            migrationBuilder.CreateIndex(
                name: "ix_commands_nonce",
                table: "commands",
                column: "nonce",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_command_transitions_command_id_at",
                table: "command_transitions",
                columns: new[] { "command_id", "at" });

            migrationBuilder.CreateIndex(
                name: "ix_break_glass_activations_user_id",
                table: "break_glass_activations",
                column: "user_id",
                unique: true,
                filter: "status IN ('pending', 'active')");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_actor_id",
                table: "audit_events",
                column: "actor_id");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_correlation_id",
                table: "audit_events",
                column: "correlation_id");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_hash",
                table: "audit_events",
                column: "hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_occurred_at",
                table: "audit_events",
                column: "occurred_at");

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_prev_hash",
                table: "audit_events",
                column: "prev_hash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_seq",
                table: "audit_events",
                column: "seq",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_audit_events_target_type_target_id",
                table: "audit_events",
                columns: new[] { "target_type", "target_id" });

            migrationBuilder.CreateIndex(
                name: "ix_assignments_contract_id",
                table: "assignments",
                column: "contract_id");

            migrationBuilder.CreateIndex(
                name: "ux_assignments_one_active_per_device",
                table: "assignments",
                column: "device_id",
                unique: true,
                filter: "status = 'active'");

            migrationBuilder.CreateIndex(
                name: "ix_approvals_command_id_approver_id",
                table: "approvals",
                columns: new[] { "command_id", "approver_id" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "fk_assignments_device_device_id",
                table: "assignments",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_command_transitions_commands_command_id",
                table: "command_transitions",
                column: "command_id",
                principalTable: "commands",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_decommission_records_device_device_id",
                table: "decommission_records",
                column: "device_id",
                principalTable: "devices",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_devices_hardware_revision_hardware_revision_id",
                table: "devices",
                column: "hardware_revision_id",
                principalTable: "hardware_revisions",
                principalColumn: "id");

            migrationBuilder.AddForeignKey(
                name: "fk_enrollments_enrollment_token_enrollment_token_id",
                table: "enrollments",
                column: "enrollment_token_id",
                principalTable: "enrollment_tokens",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_notices_notice_template_template_id",
                table: "notices",
                column: "template_id",
                principalTable: "notice_templates",
                principalColumn: "id");

            migrationBuilder.AddForeignKey(
                name: "fk_recovery_case_notes_recovery_cases_case_id",
                table: "recovery_case_notes",
                column: "case_id",
                principalTable: "recovery_cases",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_rental_contracts_customers_customer_id",
                table: "rental_contracts",
                column: "customer_id",
                principalTable: "customers",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);

            migrationBuilder.AddForeignKey(
                name: "fk_role_assignments_user_user_id",
                table: "role_assignments",
                column: "user_id",
                principalTable: "users",
                principalColumn: "id",
                onDelete: ReferentialAction.Cascade);
        }
    }
}
