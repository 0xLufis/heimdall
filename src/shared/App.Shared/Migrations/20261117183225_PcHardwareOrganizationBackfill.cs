using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// Agent-reported hardware rows (pc_hardware) were stored without an organisation, so the inventory
    /// endpoints showed every client PC's components to every tenant. Ingestion now stamps them with their
    /// client PC's organisation; this backfills the rows already stored.
    /// </summary>
    public partial class PcHardwareOrganizationBackfill : Migration
    {
        /// <summary>Gives every pc_hardware row its client PC's organisation (null for organisation-less PCs).</summary>
        public const string PcHardwareOrganizationBackfillSql = """
            UPDATE backend.inventory_items i
            SET organization_id = p.organization_id
            FROM backend.pc_hardware h, backend.client_pcs p
            WHERE h.id = i.id
              AND i.client_pc_id = p.id
              AND i.organization_id IS DISTINCT FROM p.organization_id;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(PcHardwareOrganizationBackfillSql);
        }

        /// <inheritdoc />
        /// <remarks>Nothing to undo: the stamp is the rows' correct organisation.</remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
        }
    }
}
