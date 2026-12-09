using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Rdc.Api.Migrations
{
    /// <inheritdoc />
    public partial class UCustomerType : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "customer_type",
                table: "tenants",
                type: "text",
                nullable: false,
                defaultValue: "vendor");
            // ADR-0023: wording only; existing tenants (RentFoxxy) are vendors.
            migrationBuilder.Sql("ALTER TABLE tenants ADD CONSTRAINT ck_tenants_customer_type CHECK (customer_type IN ('vendor', 'business'));");
            // M2 added offline_alert_days with default 0, so tenants seeded earlier alerted "offline too long" on every sweep.
            migrationBuilder.Sql("UPDATE tenants SET offline_alert_days = 3 WHERE offline_alert_days < 1;");
            migrationBuilder.Sql("ALTER TABLE tenants ALTER COLUMN offline_alert_days SET DEFAULT 3;");
            migrationBuilder.Sql("ALTER TABLE tenants ADD CONSTRAINT ck_tenants_offline_alert_days CHECK (offline_alert_days BETWEEN 1 AND 90);");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("ALTER TABLE tenants DROP CONSTRAINT ck_tenants_customer_type;");
            migrationBuilder.Sql("ALTER TABLE tenants DROP CONSTRAINT ck_tenants_offline_alert_days;");
            migrationBuilder.DropColumn(
                name: "customer_type",
                table: "tenants");
        }
    }
}
