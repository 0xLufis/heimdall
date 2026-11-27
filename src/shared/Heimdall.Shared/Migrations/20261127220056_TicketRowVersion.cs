using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Heimdall.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TicketRowVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // xmin is PostgreSQL's system column: Npgsql emits no DDL for it, the operation only records the
            // concurrency token in the model (MaintenanceTicketConfiguration).
            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                schema: "backend",
                table: "maintenance_tickets",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "xmin",
                schema: "backend",
                table: "maintenance_tickets");
        }
    }
}
