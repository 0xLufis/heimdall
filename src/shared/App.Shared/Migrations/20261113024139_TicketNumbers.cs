using App.Shared.Data.DatabaseObjects;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TicketNumbers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ticket_number",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ticket_number_counters",
                schema: "backend",
                columns: table => new
                {
                    organization_key = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    last_number = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_number_counters", x => x.organization_key);
                });

            // Existing tickets: numbered per organization in creation order; the counters continue from there.
            migrationBuilder.Sql(@"
UPDATE backend.maintenance_tickets t
SET ticket_number = 'TKT-' || CASE WHEN n.rn < 1000000 THEN lpad(n.rn::text, 6, '0') ELSE n.rn::text END
FROM (SELECT id, row_number() OVER (PARTITION BY coalesce(organization_id, '') ORDER BY created_at, id) AS rn
      FROM backend.maintenance_tickets) n
WHERE n.id = t.id AND t.ticket_number IS NULL;");
            migrationBuilder.Sql(@"
INSERT INTO backend.ticket_number_counters (organization_key, last_number)
SELECT coalesce(organization_id, ''), count(*) FROM backend.maintenance_tickets GROUP BY coalesce(organization_id, '')
ON CONFLICT (organization_key) DO UPDATE SET last_number = GREATEST(backend.ticket_number_counters.last_number, EXCLUDED.last_number);");

            // Safety net for inserts that bypass EF (seed scripts, SQL): the backend assigns numbers itself
            // (TicketNumberAllocator, same counters); the trigger only fills a missing one.
            migrationBuilder.Sql(TicketNumberTrigger.CreateSql);

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_organization_id_ticket_number",
                schema: "backend",
                table: "maintenance_tickets",
                columns: new[] { "organization_id", "ticket_number" },
                unique: true,
                filter: "ticket_number IS NOT NULL")
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(TicketNumberTrigger.DropSql);

            migrationBuilder.DropTable(
                name: "ticket_number_counters",
                schema: "backend");

            migrationBuilder.DropIndex(
                name: "ix_maintenance_tickets_organization_id_ticket_number",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "ticket_number",
                schema: "backend",
                table: "maintenance_tickets");
        }
    }
}
