using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Heimdall.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TicketEscalationAcknowledgement : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "escalation_acknowledged_at",
                schema: "backend",
                table: "maintenance_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "escalation_acknowledged_by",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "escalation_acknowledged_level",
                schema: "backend",
                table: "maintenance_tickets",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "escalation_acknowledged_at",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "escalation_acknowledged_by",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "escalation_acknowledged_level",
                schema: "backend",
                table: "maintenance_tickets");
        }
    }
}
