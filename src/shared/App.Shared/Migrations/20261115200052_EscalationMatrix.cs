using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class EscalationMatrix : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "escalation_level",
                schema: "backend",
                table: "maintenance_tickets",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "escalation_level_reached_at",
                schema: "backend",
                table: "maintenance_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "escalation_matrix_versions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_key = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false),
                    definition_json = table.Column<string>(type: "jsonb", nullable: false),
                    change_note = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    restored_from_version = table.Column<int>(type: "integer", nullable: true),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_escalation_matrix_versions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "escalation_runner_leases",
                schema: "backend",
                columns: table => new
                {
                    name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    lease_owner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_escalations = table.Column<int>(type: "integer", nullable: false),
                    last_run_closures = table.Column<int>(type: "integer", nullable: false),
                    version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_escalation_runner_leases", x => x.name);
                });

            migrationBuilder.CreateTable(
                name: "ticket_escalation_events",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    action = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    level = table.Column<int>(type: "integer", nullable: false),
                    level_name = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    row_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    threshold_minutes = table.Column<int>(type: "integer", nullable: true),
                    target_kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    target_value = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    target_label = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    recipients_json = table.Column<string>(type: "text", nullable: true),
                    handover = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    actor = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    matrix_version = table.Column<int>(type: "integer", nullable: true),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_escalation_events", x => x.id);
                    table.ForeignKey(
                        name: "fk_ticket_escalation_events_maintenance_tickets_ticket_id",
                        column: x => x.ticket_id,
                        principalSchema: "backend",
                        principalTable: "maintenance_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_escalation_matrix_versions_organization_key_version",
                schema: "backend",
                table: "escalation_matrix_versions",
                columns: new[] { "organization_key", "version" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ticket_escalation_events_organization_id_occurred_at",
                schema: "backend",
                table: "ticket_escalation_events",
                columns: new[] { "organization_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_escalation_events_ticket_id_occurred_at",
                schema: "backend",
                table: "ticket_escalation_events",
                columns: new[] { "ticket_id", "occurred_at" });

            migrationBuilder.CreateIndex(
                name: "ux_ticket_escalation_events_matrix_level",
                schema: "backend",
                table: "ticket_escalation_events",
                columns: new[] { "ticket_id", "level" },
                unique: true,
                filter: "source = 'Matrix' AND action = 'Escalated'");

            // Tickets escalated before the matrix existed start on L1 (time at level: since their escalation), so the
            // runner raises them from there instead of treating them as never escalated.
            migrationBuilder.Sql(
                "UPDATE backend.maintenance_tickets SET escalation_level = 1, escalation_level_reached_at = escalated_at " +
                "WHERE is_escalated AND escalation_level = 0;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "escalation_matrix_versions",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "escalation_runner_leases",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_escalation_events",
                schema: "backend");

            migrationBuilder.DropColumn(
                name: "escalation_level",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "escalation_level_reached_at",
                schema: "backend",
                table: "maintenance_tickets");
        }
    }
}
