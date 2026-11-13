using App.Shared.Data;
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
    /// Same conventions as <see cref="SearchTrigramIndexes"/>: hand-written idempotent SQL, no model change
    /// (no designer file, snapshot untouched), pg_trgm is a trusted extension. Below some ten thousand tickets the
    /// planner keeps using sequential scans; on a large existing table create the indexes with
    /// CREATE INDEX CONCURRENTLY by hand before applying the migration.
    /// </summary>
    [DbContext(typeof(AppDbContext))]
    [Migration("20261113030000_TicketSearchTrigramIndexes")]
    public class TicketSearchTrigramIndexes : Migration
    {
        public static readonly (string Index, string Column)[] TicketIndexes =
        {
            ("ix_maintenance_tickets_ticket_number_trgm", "ticket_number"),
            ("ix_maintenance_tickets_title_trgm", "title"),
            ("ix_maintenance_tickets_description_trgm", "description"),
            ("ix_maintenance_tickets_assigned_to_trgm", "assigned_to"),
            ("ix_maintenance_tickets_tags_trgm", "tags"),
            ("ix_maintenance_tickets_alarm_code_trgm", "alarm_code")
        };

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("CREATE EXTENSION IF NOT EXISTS pg_trgm WITH SCHEMA public;");
            foreach (var (index, column) in TicketIndexes)
            {
                migrationBuilder.Sql(
                    $"CREATE INDEX IF NOT EXISTS {index} ON backend.maintenance_tickets USING gin ({column} public.gin_trgm_ops);");
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            foreach (var (index, _) in TicketIndexes)
            {
                migrationBuilder.Sql($"DROP INDEX IF EXISTS backend.{index};");
            }
        }
    }
}
