using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TicketTaskLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "task_board_tasks",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    task_key = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    title = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    description = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    assignee = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    sort_order = table.Column<double>(type: "double precision", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_board_tasks", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "task_tracker_connections",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    name = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    base_url = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    deployment = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    username = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    api_token = table.Column<string>(type: "text", nullable: true),
                    webhook_secret = table.Column<string>(type: "text", nullable: true),
                    default_project_key = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    default_issue_type = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    settings_json = table.Column<string>(type: "text", nullable: true),
                    auto_close_tickets = table.Column<bool>(type: "boolean", nullable: false),
                    poll_interval_seconds = table.Column<int>(type: "integer", nullable: false),
                    webhooks_enabled = table.Column<bool>(type: "boolean", nullable: false),
                    last_polled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    next_poll_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    consecutive_failures = table.Column<int>(type: "integer", nullable: false),
                    last_error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    last_webhook_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_tracker_connections", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ticket_task_links",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    maintenance_ticket_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: true),
                    external_key = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    external_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    url = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    title = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    status = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    status_category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    assignee = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_sync_error = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    blocks_closure = table.Column<bool>(type: "boolean", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_task_links", x => x.id);
                    table.ForeignKey(
                        name: "fk_ticket_task_links_maintenance_tickets_maintenance_ticket_id",
                        column: x => x.maintenance_ticket_id,
                        principalSchema: "backend",
                        principalTable: "maintenance_tickets",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_ticket_task_links_task_tracker_connections_connection_id",
                        column: x => x.connection_id,
                        principalSchema: "backend",
                        principalTable: "task_tracker_connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "ix_task_board_tasks_organization_id",
                schema: "backend",
                table: "task_board_tasks",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_tasks_organization_id_task_key",
                schema: "backend",
                table: "task_board_tasks",
                columns: new[] { "organization_id", "task_key" },
                unique: true,
                filter: "task_key IS NOT NULL")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_task_board_tasks_status",
                schema: "backend",
                table: "task_board_tasks",
                column: "status");

            migrationBuilder.CreateIndex(
                name: "ix_task_tracker_connections_enabled_next_poll_at",
                schema: "backend",
                table: "task_tracker_connections",
                columns: new[] { "enabled", "next_poll_at" });

            migrationBuilder.CreateIndex(
                name: "ix_task_tracker_connections_organization_id",
                schema: "backend",
                table: "task_tracker_connections",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_connection_id",
                schema: "backend",
                table: "ticket_task_links",
                column: "connection_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_maintenance_ticket_id",
                schema: "backend",
                table: "ticket_task_links",
                column: "maintenance_ticket_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_maintenance_ticket_id_provider_connection",
                schema: "backend",
                table: "ticket_task_links",
                columns: new[] { "maintenance_ticket_id", "provider", "connection_id", "external_key" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_organization_id",
                schema: "backend",
                table: "ticket_task_links",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_provider_connection_id_external_key",
                schema: "backend",
                table: "ticket_task_links",
                columns: new[] { "provider", "connection_id", "external_key" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_task_links_provider_external_id",
                schema: "backend",
                table: "ticket_task_links",
                columns: new[] { "provider", "external_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "task_board_tasks",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_task_links",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "task_tracker_connections",
                schema: "backend");
        }
    }
}
