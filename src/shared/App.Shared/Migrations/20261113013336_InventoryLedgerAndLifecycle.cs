using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class InventoryLedgerAndLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "condition",
                schema: "backend",
                table: "inventory_items",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "created_at",
                schema: "backend",
                table: "inventory_items",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "updated_at",
                schema: "backend",
                table: "inventory_items",
                type: "timestamp with time zone",
                nullable: false,
                defaultValue: new DateTimeOffset(new DateTime(1, 1, 1, 0, 0, 0, 0, DateTimeKind.Unspecified), new TimeSpan(0, 0, 0, 0, 0)));

            // Existing items: registered at their purchase date (else now); a part that has been
            // anywhere but storage counts as used, decommissioned ones as obsolete.
            migrationBuilder.Sql(@"
UPDATE backend.inventory_items SET
    created_at = COALESCE(purchase_date, now()),
    updated_at = COALESCE(purchase_date, now()),
    condition = CASE
        WHEN equipment_status IS NULL OR equipment_status IN ('InStorage', 'InStock') THEN 'New'
        WHEN equipment_status IN ('Decommissioned', 'Scrapped') THEN 'Obsolete'
        ELSE 'Used' END;");

            migrationBuilder.CreateTable(
                name: "inventory_usage_records",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    inventory_item_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    quantity_delta = table.Column<int>(type: "integer", nullable: false),
                    quantity_after = table.Column<int>(type: "integer", nullable: true),
                    serialized_item_id = table.Column<Guid>(type: "uuid", nullable: true),
                    condition = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    production_line = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    project = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    department = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    technician = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: true),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: true),
                    notes = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    performed_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    performed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_usage_records", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_inventory_usage_records_inventory_item_id_performed_at",
                schema: "backend",
                table: "inventory_usage_records",
                columns: new[] { "inventory_item_id", "performed_at" });

            migrationBuilder.CreateIndex(
                name: "ix_inventory_usage_records_organization_id",
                schema: "backend",
                table: "inventory_usage_records",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_usage_records_performed_at",
                schema: "backend",
                table: "inventory_usage_records",
                column: "performed_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inventory_usage_records",
                schema: "backend");

            migrationBuilder.DropColumn(
                name: "condition",
                schema: "backend",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "created_at",
                schema: "backend",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "updated_at",
                schema: "backend",
                table: "inventory_items");
        }
    }
}
