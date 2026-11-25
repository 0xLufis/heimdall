namespace Heimdall.Shared.Data.DatabaseObjects;

/// <summary>
/// Column defaults the pre-squash migration chain left in the database but the EF model does not declare.
///
/// When a migration added a NOT NULL column to an existing table, EF filled the existing rows through a column default
/// (<c>AddColumn(defaultValue: ...)</c>: <c>false</c>, <c>0</c>, <c>''</c>, <c>'-infinity'</c>, the empty GUID), and
/// that default stayed on the column; a few came from hand-written <c>ADD COLUMN ... DEFAULT</c>. EF never reads them
/// (it always writes these columns), so the model and its snapshot do not know them, and a migration generated from the
/// model would leave them out. The baseline re-creates them so a database built from it has exactly the schema the old
/// chain built, and raw-SQL writers that omit these columns keep working: the dev seed pipeline
/// (<c>seed_data/seed_pipeline.py</c>) inserts suppliers without <c>created_at</c> / <c>lead_time_days</c> and
/// inventory items without <c>condition</c> / <c>created_at</c> / <c>updated_at</c>.
///
/// Several of them invent data (a <c>-infinity</c> timestamp, the empty GUID as an id). Removing them is a separate
/// change: first make every raw-SQL writer set these columns, then drop the defaults in a migration.
/// </summary>
public static class LegacyColumnDefaults
{
    /// <summary>(table in <c>backend</c>, column, default expression as PostgreSQL prints it).</summary>
    public static readonly IReadOnlyList<(string Table, string Column, string Default)> Defaults =
    [
        ("\"StationControllers\"", "id", "'00000000-0000-0000-0000-000000000000'::uuid"),
        ("\"StationControllers\"", "created_at", "'-infinity'::timestamp with time zone"),
        ("client_certificates", "is_root_ca", "false"),
        ("delegation_recipes", "is_complete_machine_dedication", "false"),
        ("delegation_recipes", "is_technology_primary", "true"),
        ("delegation_recipes", "machine_group_ids_json", "'[]'::text"),
        ("delegation_recipes", "maintenance_group_ids_json", "'[]'::text"),
        ("inventory_items", "equipment_status", "''::character varying"),
        ("inventory_items", "is_stock_item", "false"),
        ("inventory_items", "condition", "''::character varying"),
        ("inventory_items", "created_at", "'-infinity'::timestamp with time zone"),
        ("inventory_items", "updated_at", "'-infinity'::timestamp with time zone"),
        ("machine_groups", "group_type", "''::text"),
        ("maintenance_tickets", "is_escalated", "false"),
        ("maintenance_tickets", "pending_reason", "''::text"),
        ("maintenance_tickets", "escalation_handover_state", "''::text"),
        ("maintenance_tickets", "is_line_stop", "false"),
        ("maintenance_tickets", "issue_type", "''::character varying"),
        ("maintenance_tickets", "originator_type", "''::character varying"),
        ("maintenance_tickets", "escalation_level", "0"),
        ("software_assets", "software_type", "0"),
        ("software_assets", "status", "''::character varying"),
        ("stations", "status", "'active'::character varying"),
        ("suppliers", "created_at", "'-infinity'::timestamp with time zone"),
        ("suppliers", "lead_time_days", "0"),
        ("ticket_error_templates", "current_version", "1"),
    ];

    /// <summary>One <c>ALTER TABLE</c> per table, setting that table's defaults.</summary>
    public static IEnumerable<string> SetDefaultSql() =>
        Defaults.GroupBy(d => d.Table).Select(table =>
            $"ALTER TABLE backend.{table.Key} " +
            string.Join(", ", table.Select(d => $"ALTER COLUMN {d.Column} SET DEFAULT {d.Default}")) + ";");
}
