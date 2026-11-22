using System;
using App.Shared.Data.DatabaseObjects;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// <c>inventory_items.template_id</c>: the catalogue template an item was logged from (restricted foreign key),
    /// plus a trigger keeping the link tenant-consistent for every writer (EF, seed scripts, SQL): the template is
    /// shared (no organization) or belongs to the item's organization.
    /// </summary>
    public partial class InventoryItemTemplateLink : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "template_id",
                schema: "backend",
                table: "inventory_items",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_inventory_items_template_id",
                schema: "backend",
                table: "inventory_items",
                column: "template_id");

            migrationBuilder.AddForeignKey(
                name: "fk_inventory_items_inventory_asset_templates_template_id",
                schema: "backend",
                table: "inventory_items",
                column: "template_id",
                principalSchema: "backend",
                principalTable: "inventory_asset_templates",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.Sql(InventoryItemTemplateTenantGuard.CreateSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(InventoryItemTemplateTenantGuard.DropSql);

            migrationBuilder.DropForeignKey(
                name: "fk_inventory_items_inventory_asset_templates_template_id",
                schema: "backend",
                table: "inventory_items");

            migrationBuilder.DropIndex(
                name: "ix_inventory_items_template_id",
                schema: "backend",
                table: "inventory_items");

            migrationBuilder.DropColumn(
                name: "template_id",
                schema: "backend",
                table: "inventory_items");
        }
    }
}
