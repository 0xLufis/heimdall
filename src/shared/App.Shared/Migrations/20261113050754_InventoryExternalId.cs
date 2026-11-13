using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class InventoryExternalId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "external_id",
                schema: "backend",
                table: "inventory_items",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_organization_id_external_id",
                schema: "backend",
                table: "inventory_items",
                columns: new[] { "organization_id", "external_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_inventory_items_organization_id_external_id",
                schema: "backend",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "external_id",
                schema: "backend",
                table: "inventory_items");
        }
    }
}
