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
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION backend.assign_ticket_number() RETURNS trigger LANGUAGE plpgsql AS $$
DECLARE next_number bigint;
BEGIN
    IF NEW.ticket_number IS NULL THEN
        INSERT INTO backend.ticket_number_counters (organization_key, last_number)
        VALUES (coalesce(NEW.organization_id, ''), 1)
        ON CONFLICT (organization_key) DO UPDATE SET last_number = backend.ticket_number_counters.last_number + 1
        RETURNING last_number INTO next_number;
        NEW.ticket_number := 'TKT-' || CASE WHEN next_number < 1000000 THEN lpad(next_number::text, 6, '0') ELSE next_number::text END;
    END IF;
    RETURN NEW;
END $$;");
            migrationBuilder.Sql(@"
DROP TRIGGER IF EXISTS trg_maintenance_tickets_ticket_number ON backend.maintenance_tickets;
CREATE TRIGGER trg_maintenance_tickets_ticket_number BEFORE INSERT ON backend.maintenance_tickets
FOR EACH ROW EXECUTE FUNCTION backend.assign_ticket_number();");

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
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS trg_maintenance_tickets_ticket_number ON backend.maintenance_tickets;");
            migrationBuilder.Sql("DROP FUNCTION IF EXISTS backend.assign_ticket_number();");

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
