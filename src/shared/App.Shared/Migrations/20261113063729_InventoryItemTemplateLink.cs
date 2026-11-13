using System;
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
        /// <summary>The tenant guard (function and trigger); public so PostgreSQL tests can install it after <c>EnsureCreated</c>.</summary>
        public const string TenantGuardSql = @"
CREATE OR REPLACE FUNCTION backend.check_inventory_item_template_tenant() RETURNS trigger LANGUAGE plpgsql AS $$
BEGIN
    IF NEW.template_id IS NOT NULL AND EXISTS (
        SELECT 1 FROM backend.inventory_asset_templates t
        WHERE t.id = NEW.template_id AND t.organization_id IS NOT NULL AND t.organization_id IS DISTINCT FROM NEW.organization_id) THEN
        RAISE EXCEPTION 'inventory item % cannot use template % of another organization', NEW.id, NEW.template_id
            USING ERRCODE = 'check_violation';
    END IF;
    RETURN NEW;
END $$;
DROP TRIGGER IF EXISTS trg_inventory_items_template_tenant ON backend.inventory_items;
CREATE TRIGGER trg_inventory_items_template_tenant BEFORE INSERT OR UPDATE OF template_id, organization_id ON backend.inventory_items
FOR EACH ROW EXECUTE FUNCTION backend.check_inventory_item_template_tenant();";

        /// <summary>Removes <see cref="TenantGuardSql"/>.</summary>
        public const string DropTenantGuardSql = @"
DROP TRIGGER IF EXISTS trg_inventory_items_template_tenant ON backend.inventory_items;
DROP FUNCTION IF EXISTS backend.check_inventory_item_template_tenant();";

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

            migrationBuilder.Sql(TenantGuardSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DropTenantGuardSql);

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
