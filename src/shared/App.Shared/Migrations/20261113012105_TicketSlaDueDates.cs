using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TicketSlaDueDates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sla_due_at",
                schema: "backend",
                table: "maintenance_tickets",
                type: "timestamp with time zone",
                nullable: true);

            // Existing tickets get the due date of the default TicketSlaPolicy (Critical 12 h, High 24 h,
            // Medium 72 h, Low 168 h); a stored TicketSlaPolicy setting applies to new tickets and priority changes.
            migrationBuilder.Sql(@"
UPDATE backend.maintenance_tickets SET sla_due_at = created_at + CASE lower(priority)
    WHEN 'critical' THEN interval '12 hours'
    WHEN 'high' THEN interval '24 hours'
    WHEN 'low' THEN interval '168 hours'
    ELSE interval '72 hours' END
WHERE sla_due_at IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "sla_due_at",
                schema: "backend",
                table: "maintenance_tickets");
        }
    }
}
