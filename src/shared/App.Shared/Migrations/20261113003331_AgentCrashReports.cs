using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class AgentCrashReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "agent_crash_reports",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: true),
                    machine_identifier = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    hostname = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    crashed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    received_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    exit_code = table.Column<int>(type: "integer", nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    exception_type = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: true),
                    stack_trace = table.Column<string>(type: "text", nullable: true),
                    working_set_bytes = table.Column<long>(type: "bigint", nullable: false),
                    thread_count = table.Column<int>(type: "integer", nullable: false),
                    environment_info = table.Column<string>(type: "text", nullable: true),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_agent_crash_reports", x => x.id);
                    table.ForeignKey(
                        name: "fk_agent_crash_reports_client_pcs_client_pc_id",
                        column: x => x.client_pc_id,
                        principalSchema: "backend",
                        principalTable: "client_pcs",
                        principalColumn: "id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateIndex(
                name: "ix_agent_crash_reports_client_pc_id_crashed_at_utc",
                schema: "backend",
                table: "agent_crash_reports",
                columns: new[] { "client_pc_id", "crashed_at_utc" });

            migrationBuilder.CreateIndex(
                name: "ix_agent_crash_reports_machine_identifier",
                schema: "backend",
                table: "agent_crash_reports",
                column: "machine_identifier");

            migrationBuilder.CreateIndex(
                name: "ix_agent_crash_reports_organization_id",
                schema: "backend",
                table: "agent_crash_reports",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "agent_crash_reports",
                schema: "backend");
        }
    }
}
