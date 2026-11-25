namespace Heimdall.Shared.Data.DatabaseObjects;

/// <summary>
/// The pg_trgm extension and the GIN trigram indexes behind <c>GET /api/v1/search</c>: the inventory and ticket columns
/// the global search matches with ILIKE (station names are resolved to ids first and matched through the
/// <c>machine_id</c> index), so the per-token OR becomes a BitmapOr of index scans.
///
/// Not part of the EF model (EF cannot express an operator-class index on a non-model extension), so the migration
/// creates them with raw SQL and the model snapshot never mentions them. The search works without them (sequential
/// ILIKE scans, faster than any index below roughly ten thousand rows). pg_trgm is a trusted extension: the migration
/// role needs CREATE on the database, not superuser. It is pinned to <c>public</c> so the operator class resolves the
/// same way for every role. On a database that already holds a large table, create an index by hand with
/// <c>CREATE INDEX CONCURRENTLY</c> first so writes are not blocked.
/// </summary>
public static class TrigramSearchIndexes
{
    /// <summary>Installs pg_trgm in <c>public</c> (idempotent).</summary>
    public const string CreateExtensionSql = "CREATE EXTENSION IF NOT EXISTS pg_trgm WITH SCHEMA public;";

    /// <summary>Trigram indexes on <c>backend.inventory_items</c>: (index name, column).</summary>
    public static readonly IReadOnlyList<(string Index, string Column)> InventoryIndexes =
    [
        ("ix_inventory_items_name_trgm", "name"),
        ("ix_inventory_items_display_name_trgm", "display_name"),
        ("ix_inventory_items_serial_number_trgm", "serial_number"),
        ("ix_inventory_items_storage_location_trgm", "storage_location"),
    ];

    /// <summary>Trigram indexes on <c>backend.maintenance_tickets</c>: (index name, column).</summary>
    public static readonly IReadOnlyList<(string Index, string Column)> TicketIndexes =
    [
        ("ix_maintenance_tickets_ticket_number_trgm", "ticket_number"),
        ("ix_maintenance_tickets_title_trgm", "title"),
        ("ix_maintenance_tickets_description_trgm", "description"),
        ("ix_maintenance_tickets_assigned_to_trgm", "assigned_to"),
        ("ix_maintenance_tickets_tags_trgm", "tags"),
        ("ix_maintenance_tickets_alarm_code_trgm", "alarm_code"),
    ];

    /// <summary>The idempotent <c>CREATE INDEX</c> statements for <paramref name="indexes"/> on <c>backend.<paramref name="table"/></c>.</summary>
    public static IEnumerable<string> CreateIndexSql(string table, IEnumerable<(string Index, string Column)> indexes) =>
        indexes.Select(i => $"CREATE INDEX IF NOT EXISTS {i.Index} ON backend.{table} USING gin ({i.Column} public.gin_trgm_ops);");

    /// <summary>The <c>DROP INDEX</c> statements for <paramref name="indexes"/>.</summary>
    public static IEnumerable<string> DropIndexSql(IEnumerable<(string Index, string Column)> indexes) =>
        indexes.Select(i => $"DROP INDEX IF EXISTS backend.{i.Index};");
}
