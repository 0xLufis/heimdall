namespace Heimdall.Shared.Data.DatabaseObjects;

/// <summary>
/// <c>backend.check_inventory_item_template_tenant()</c> and the trigger <c>trg_inventory_items_template_tenant</c>: keeps
/// <c>inventory_items.template_id</c> tenant-consistent for every writer (EF, seed scripts, SQL). The template must be
/// shared (no organization) or belong to the item's organization; otherwise the write fails with
/// <c>check_violation</c>.
///
/// Not part of the EF model (EF has no notion of functions or triggers), so the migration creates it with raw SQL.
/// Public so PostgreSQL tests can install it on a database made with <c>EnsureCreated</c>.
/// </summary>
public static class InventoryItemTemplateTenantGuard
{
    /// <summary>Creates (or replaces) the function and the trigger.</summary>
    public const string CreateSql = @"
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

    /// <summary>Removes <see cref="CreateSql"/>.</summary>
    public const string DropSql = @"
DROP TRIGGER IF EXISTS trg_inventory_items_template_tenant ON backend.inventory_items;
DROP FUNCTION IF EXISTS backend.check_inventory_item_template_tenant();";
}
