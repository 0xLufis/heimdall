using Heimdall.Shared.Data;
using Heimdall.Shared.Data.DatabaseObjects;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The EF migrations start with one baseline (<c>InitialSchema</c>); later migrations add to it. The model snapshot does
/// not know the hand-written database objects (<see cref="Heimdall.Shared.Data.DatabaseObjects"/>), so these tests check
/// that the baseline still creates them, after the tables they attach to, and removes them again in <c>Down</c>.
/// </summary>
public class InitialSchemaMigrationTests
{
    private const string Provider = "Npgsql.EntityFrameworkCore.PostgreSQL";

    private static AppDbContext Offline() =>
        ScratchPostgresDatabase.Context("Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused");

    private static Migration Baseline(AppDbContext db)
    {
        var assembly = db.GetService<IMigrationsAssembly>();
        // The first migration (ids sort by their timestamp) is the baseline.
        var (id, type) = assembly.Migrations.OrderBy(m => m.Key, StringComparer.Ordinal).First();
        Assert.EndsWith("_InitialSchema", id);
        return assembly.CreateMigration(type, Provider);
    }

    private static IEnumerable<string> HandWrittenCreateSql() =>
        new[] { TrigramSearchIndexes.CreateExtensionSql }
            .Concat(TrigramSearchIndexes.CreateIndexSql("inventory_items", TrigramSearchIndexes.InventoryIndexes))
            .Concat(TrigramSearchIndexes.CreateIndexSql("maintenance_tickets", TrigramSearchIndexes.TicketIndexes))
            .Append(TicketNumberTrigger.CreateSql)
            .Append(InventoryItemTemplateTenantGuard.CreateSql)
            .Append(AuditLogAppendOnlyTrigger.CreateSql);

    [Fact]
    public void TheModelHasNoChangesMissingFromTheBaseline()
    {
        using var db = Offline();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Up_CreatesEveryHandWrittenObject_AfterItsTable()
    {
        using var db = Offline();
        var up = Baseline(db).UpOperations.ToList();
        int TableCreated(string table) => up.FindIndex(o => o is CreateTableOperation t && t.Schema == "backend" && t.Name == table);
        int SqlRun(string sql) => up.FindIndex(o => o is SqlOperation s && s.Sql == sql);

        foreach (var sql in HandWrittenCreateSql())
        {
            Assert.True(SqlRun(sql) >= 0, $"missing from Up: {sql}");
        }
        foreach (var sql in TrigramSearchIndexes.CreateIndexSql("inventory_items", TrigramSearchIndexes.InventoryIndexes))
        {
            Assert.True(SqlRun(sql) > TableCreated("inventory_items"));
            Assert.True(SqlRun(sql) > SqlRun(TrigramSearchIndexes.CreateExtensionSql));
        }
        foreach (var sql in TrigramSearchIndexes.CreateIndexSql("maintenance_tickets", TrigramSearchIndexes.TicketIndexes))
        {
            Assert.True(SqlRun(sql) > TableCreated("maintenance_tickets"));
            Assert.True(SqlRun(sql) > SqlRun(TrigramSearchIndexes.CreateExtensionSql));
        }
        Assert.True(SqlRun(TicketNumberTrigger.CreateSql) > TableCreated("maintenance_tickets"));
        Assert.True(SqlRun(TicketNumberTrigger.CreateSql) > TableCreated("ticket_number_counters"));
        Assert.True(SqlRun(InventoryItemTemplateTenantGuard.CreateSql) > TableCreated("inventory_items"));
        Assert.True(SqlRun(InventoryItemTemplateTenantGuard.CreateSql) > TableCreated("inventory_asset_templates"));
        Assert.True(SqlRun(AuditLogAppendOnlyTrigger.CreateSql) > TableCreated("audit_logs"));
        var lastTable = up.FindLastIndex(o => o is CreateTableOperation);
        foreach (var sql in LegacyColumnDefaults.SetDefaultSql())
        {
            Assert.True(SqlRun(sql) > lastTable, $"missing from Up or before a table: {sql}");
        }
    }

    [Fact]
    public void Down_RemovesEveryHandWrittenObject_BeforeItsTable()
    {
        using var db = Offline();
        var down = Baseline(db).DownOperations.ToList();
        int TableDropped(string table) => down.FindIndex(o => o is DropTableOperation t && t.Schema == "backend" && t.Name == table);
        int SqlRun(string sql) => down.FindIndex(o => o is SqlOperation s && s.Sql == sql);

        Assert.InRange(SqlRun(TicketNumberTrigger.DropSql), 0, TableDropped("maintenance_tickets"));
        Assert.InRange(SqlRun(InventoryItemTemplateTenantGuard.DropSql), 0, TableDropped("inventory_items"));
        Assert.InRange(SqlRun(AuditLogAppendOnlyTrigger.DropSql), 0, TableDropped("audit_logs"));
        foreach (var sql in TrigramSearchIndexes.DropIndexSql(TrigramSearchIndexes.InventoryIndexes.Concat(TrigramSearchIndexes.TicketIndexes)))
        {
            Assert.True(SqlRun(sql) >= 0, $"missing from Down: {sql}");
        }
    }

    [PostgresFact]
    public async Task OnPostgres_TheBaselineCreatesTheHandWrittenObjects_AndRevertsAndReappliesCleanly()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_baseline", applyMigrations: true);
        await using var dataSource = database.BackendDataSource();
        await using (var db = ScratchPostgresDatabase.Context(dataSource))
        {
            await AssertHandWrittenObjectsAsync(db, present: true);
            // The legacy defaults are there: a raw insert that omits the columns (as the dev seed does) succeeds.
            await db.Database.ExecuteSqlRawAsync("INSERT INTO backend.suppliers (id, name) VALUES (gen_random_uuid(), 'Raw supplier')");
            Assert.Equal(0, await Count(db, "SELECT lead_time_days AS \"Value\" FROM backend.suppliers"));
            Assert.Equal(LegacyColumnDefaults.Defaults.Count, await Count(db,
                "SELECT count(*)::int AS \"Value\" FROM information_schema.columns WHERE table_schema = 'backend' AND column_default IS NOT NULL " +
                "AND column_default NOT LIKE 'nextval%' AND (table_name, column_name) NOT IN " +
                "(('organization_settings', 'time_zone'), ('task_board_tasks', 'priority'), ('task_board_tasks', 'severity'))"));

            // The audit trigger is live: an UPDATE of an audit row is refused.
            db.AuditLogs.Add(new AuditLog { Action = "CREATE", EntityType = "Machine", EntityId = "m-1" });
            await db.SaveChangesAsync();
            await Assert.ThrowsAsync<Npgsql.PostgresException>(() => db.AuditLogs.ExecuteUpdateAsync(s => s.SetProperty(a => a.UserName, "x")));
        }

        await using (var db = ScratchPostgresDatabase.Context(dataSource))
        {
            var migrator = db.GetService<IMigrator>();
            // Down drops the audit table with its (append-only) rows; DROP TABLE is not refused by the trigger.
            await migrator.MigrateAsync(Migration.InitialDatabase);
            await AssertHandWrittenObjectsAsync(db, present: false);
            Assert.Equal(0, await Count(db, "SELECT count(*)::int AS \"Value\" FROM pg_tables WHERE schemaname = 'backend'"));

            await migrator.MigrateAsync();
            await AssertHandWrittenObjectsAsync(db, present: true);
            Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        }
    }

    private static async Task<int> Count(AppDbContext db, string sql) =>
        await db.Database.SqlQueryRaw<int>(sql).SingleAsync();

    private static async Task AssertHandWrittenObjectsAsync(AppDbContext db, bool present)
    {
        var triggers = await db.Database.SqlQueryRaw<string>(
            "SELECT tgname AS \"Value\" FROM pg_trigger WHERE NOT tgisinternal ORDER BY 1").ToListAsync();
        var functions = await db.Database.SqlQueryRaw<string>(
            "SELECT p.proname AS \"Value\" FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'backend' ORDER BY 1").ToListAsync();
        var indexes = await db.Database.SqlQueryRaw<string>(
            "SELECT indexname AS \"Value\" FROM pg_indexes WHERE schemaname = 'backend' AND indexname LIKE '%\\_trgm' ORDER BY 1").ToListAsync();

        string[] expectedTriggers = ["audit_logs_immutable_rows", "audit_logs_immutable_truncate", "trg_inventory_items_template_tenant", "trg_maintenance_tickets_ticket_number"];
        string[] expectedFunctions = ["assign_ticket_number", "audit_logs_immutable", "check_inventory_item_template_tenant"];
        var expectedIndexes = TrigramSearchIndexes.InventoryIndexes.Concat(TrigramSearchIndexes.TicketIndexes).Select(i => i.Index).Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(present ? expectedTriggers : [], triggers);
        Assert.Equal(present ? expectedFunctions : [], functions);
        Assert.Equal(present ? expectedIndexes : [], indexes);
        // The extension stays installed after Down (other objects may depend on it), as the old chain left it.
        Assert.Equal(1, await Count(db, "SELECT count(*)::int AS \"Value\" FROM pg_extension WHERE extname = 'pg_trgm'"));
    }
}
