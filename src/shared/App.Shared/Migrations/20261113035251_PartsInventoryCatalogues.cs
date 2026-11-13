using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class PartsInventoryCatalogues : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "inventory_asset_templates",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    top_level_category = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    extends_template_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    identifier_pattern = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    sequential_counter = table.Column<int>(type: "integer", nullable: false),
                    description = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    fixed_fields_json = table.Column<string>(type: "jsonb", nullable: false),
                    instance_fields_schema_json = table.Column<string>(type: "jsonb", nullable: false),
                    tags = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_asset_templates", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inventory_spare_part_policies",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    machine_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    machine_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    part_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    part_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    custom_identifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    units_per_machine = table.Column<int>(type: "integer", nullable: false),
                    fractional_ratio = table.Column<double>(type: "double precision", nullable: false),
                    min_quantity = table.Column<double>(type: "double precision", nullable: true),
                    min_quantity_scalar = table.Column<double>(type: "double precision", nullable: true),
                    upper_bound_quantity = table.Column<int>(type: "integer", nullable: true),
                    upper_bound_cost_eur = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    active_machines_in_production = table.Column<int>(type: "integer", nullable: false),
                    unit_price_eur = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    alternate_part_ids = table.Column<string>(type: "jsonb", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_spare_part_policies", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "inventory_suppliers",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    website = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    contact_person = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    email = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    phone_number = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    lead_time_days = table.Column<int>(type: "integer", nullable: true),
                    address = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    notes = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_inventory_suppliers", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_inventory_asset_templates_organization_id_key",
                schema: "backend",
                table: "inventory_asset_templates",
                columns: new[] { "organization_id", "key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_inventory_spare_part_policies_organization_id_key",
                schema: "backend",
                table: "inventory_spare_part_policies",
                columns: new[] { "organization_id", "key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_inventory_spare_part_policies_part_id",
                schema: "backend",
                table: "inventory_spare_part_policies",
                column: "part_id");

            migrationBuilder.CreateIndex(
                name: "ix_inventory_suppliers_organization_id_key",
                schema: "backend",
                table: "inventory_suppliers",
                columns: new[] { "organization_id", "key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "inventory_asset_templates",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_spare_part_policies",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "inventory_suppliers",
                schema: "backend");
        }
    }
}
