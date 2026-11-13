using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class AgentEventLifecycleColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "event_id",
                schema: "backend",
                table: "agent_events",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "payload_json",
                schema: "backend",
                table: "agent_events",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "phase",
                schema: "backend",
                table: "agent_events",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "session_id",
                schema: "backend",
                table: "agent_events",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_agent_events_client_pc_id_source_timestamp",
                schema: "backend",
                table: "agent_events",
                columns: new[] { "client_pc_id", "source", "timestamp" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_agent_events_client_pc_id_source_timestamp",
                schema: "backend",
                table: "agent_events");

            migrationBuilder.DropColumn(
                name: "event_id",
                schema: "backend",
                table: "agent_events");

            migrationBuilder.DropColumn(
                name: "payload_json",
                schema: "backend",
                table: "agent_events");

            migrationBuilder.DropColumn(
                name: "phase",
                schema: "backend",
                table: "agent_events");

            migrationBuilder.DropColumn(
                name: "session_id",
                schema: "backend",
                table: "agent_events");
        }
    }
}
