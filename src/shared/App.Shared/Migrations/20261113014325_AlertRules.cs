using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class AlertRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "alert_events",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_id = table.Column<Guid>(type: "uuid", nullable: false),
                    rule_name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    condition_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    severity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    message = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    observed_value = table.Column<double>(type: "double precision", nullable: true),
                    threshold = table.Column<double>(type: "double precision", nullable: true),
                    triggered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    acknowledged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    acknowledged_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_events", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "alert_rules",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    is_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    condition_type = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: true),
                    metric = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    comparison = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    threshold = table.Column<double>(type: "double precision", nullable: true),
                    stale_after_seconds = table.Column<int>(type: "integer", nullable: true),
                    open_ticket_threshold = table.Column<int>(type: "integer", nullable: true),
                    ticket_priority = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    severity = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    cooldown_seconds = table.Column<int>(type: "integer", nullable: false),
                    created_by = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_alert_rules", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_alert_events_machine_id_triggered_at",
                schema: "backend",
                table: "alert_events",
                columns: new[] { "machine_id", "triggered_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_events_organization_id_triggered_at",
                schema: "backend",
                table: "alert_events",
                columns: new[] { "organization_id", "triggered_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_events_rule_id_machine_id_triggered_at",
                schema: "backend",
                table: "alert_events",
                columns: new[] { "rule_id", "machine_id", "triggered_at" });

            migrationBuilder.CreateIndex(
                name: "ix_alert_rules_machine_id",
                schema: "backend",
                table: "alert_rules",
                column: "machine_id");

            migrationBuilder.CreateIndex(
                name: "ix_alert_rules_organization_id",
                schema: "backend",
                table: "alert_rules",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "alert_events",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "alert_rules",
                schema: "backend");
        }
    }
}
