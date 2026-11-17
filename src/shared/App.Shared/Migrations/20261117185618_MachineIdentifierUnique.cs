using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// One client PC per machine identifier (agent reports are matched and commands signed by it). Existing duplicates
    /// would make the unique index fail, so they are resolved first, deterministically: blank identifiers become null;
    /// of several PCs with one identifier, the one that keeps it is the first by (placeholder MAC
    /// <c>00:00:00:00:00:00</c> of a PLC-path registration last, most recently seen first, id); the others lose the
    /// identifier and get a Warning agent event (source <c>Heimdall</c>) naming the PC that kept it, so an operator can
    /// delete a stale duplicate. Their queued commands are no longer delivered (they expire).
    /// </summary>
    public partial class MachineIdentifierUnique : Migration
    {
        /// <summary>Clears blank and duplicate machine identifiers (see the class remarks); idempotent.</summary>
        public const string DeduplicateMachineIdentifiersSql = """
            UPDATE backend.client_pcs SET machine_identifier = NULL
            WHERE machine_identifier IS NOT NULL AND btrim(machine_identifier) = '';

            WITH ranked AS (
                SELECT id, machine_identifier,
                       first_value(id) OVER w AS kept_id,
                       row_number() OVER w AS rank
                FROM backend.client_pcs
                WHERE machine_identifier IS NOT NULL
                WINDOW w AS (PARTITION BY machine_identifier
                             ORDER BY (mac_address = '00:00:00:00:00:00'), last_online DESC NULLS LAST, id)
            ), cleared AS (
                UPDATE backend.client_pcs p
                SET machine_identifier = NULL
                FROM ranked r
                WHERE r.id = p.id AND r.rank > 1
                RETURNING p.id, p.organization_id, r.machine_identifier, r.kept_id
            )
            INSERT INTO backend.agent_events (id, client_pc_id, source, message, level, "timestamp", organization_id)
            SELECT gen_random_uuid(), c.id, 'Heimdall',
                   format('Machine identifier %s removed from this client PC: client PC %s had the same identifier and keeps it '
                       || '(machine identifiers are unique now). Agent reports and commands for it go to that client PC; '
                       || 'delete this one if it is a stale duplicate.', c.machine_identifier, c.kept_id),
                   'Warning', now(), c.organization_id
            FROM cleared c;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(DeduplicateMachineIdentifiersSql);

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_machine_identifier",
                schema: "backend",
                table: "client_pcs",
                column: "machine_identifier",
                unique: true,
                filter: "machine_identifier IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_client_pcs_machine_identifier",
                schema: "backend",
                table: "client_pcs");
        }
    }
}
