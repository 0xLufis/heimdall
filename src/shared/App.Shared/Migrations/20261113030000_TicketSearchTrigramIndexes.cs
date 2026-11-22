using App.Shared.Data;
using App.Shared.Data.DatabaseObjects;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// Index support for the ticket kind of <c>GET /api/v1/search</c>: GIN trigram indexes on the
    /// <c>maintenance_tickets</c> columns the search matches with ILIKE (station names are resolved to ids first
    /// and matched through the existing <c>machine_id</c> index), so the per-token OR is a BitmapOr of index scans.
    ///
    /// Same conventions as <see cref="SearchTrigramIndexes"/> (objects in <see cref="TrigramSearchIndexes"/>): hand-written idempotent SQL, no model change
    /// (no designer file, snapshot untouched), pg_trgm is a trusted extension. Below some ten thousand tickets the
    /// planner keeps using sequential scans; on a large existing table create the indexes with
    /// CREATE INDEX CONCURRENTLY by hand before applying the migration.
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261113030000_TicketSearchTrigramIndexes")]
    public class TicketSearchTrigramIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(TrigramSearchIndexes.CreateExtensionSql);
            foreach (var sql in TrigramSearchIndexes.CreateIndexSql("maintenance_tickets", TrigramSearchIndexes.TicketIndexes))
            {
                migrationBuilder.Sql(sql);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var sql in TrigramSearchIndexes.DropIndexSql(TrigramSearchIndexes.TicketIndexes))
            {
                migrationBuilder.Sql(sql);
            }
        }
    }
}
