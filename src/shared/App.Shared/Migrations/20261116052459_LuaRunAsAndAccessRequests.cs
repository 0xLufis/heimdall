using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class LuaRunAsAndAccessRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "run_as_user_id",
                schema: "backend",
                table: "lua_scripts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "run_as_user_name",
                schema: "backend",
                table: "lua_scripts",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "run_as_user_id",
                schema: "backend",
                table: "lua_script_schedules",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "run_as_user_name",
                schema: "backend",
                table: "lua_script_schedules",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "run_as",
                schema: "backend",
                table: "lua_script_runs",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "lua_access_requests",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    script_id = table.Column<Guid>(type: "uuid", nullable: false),
                    script_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    right = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    reason = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    source_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    requested_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    requested_by_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    requested_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    decided_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    decided_by_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    decision_note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_by_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    closed_by_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_note = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lua_access_requests", x => x.id);
                    table.ForeignKey(
                        name: "fk_lua_access_requests_lua_scripts_script_id",
                        column: x => x.script_id,
                        principalSchema: "backend",
                        principalTable: "lua_scripts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_lua_access_requests_organization_id_status",
                schema: "backend",
                table: "lua_access_requests",
                columns: new[] { "organization_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ix_lua_access_requests_requested_by_user_id",
                schema: "backend",
                table: "lua_access_requests",
                column: "requested_by_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_lua_access_requests_script_id_status",
                schema: "backend",
                table: "lua_access_requests",
                columns: new[] { "script_id", "status" });

            migrationBuilder.CreateIndex(
                name: "ux_lua_access_requests_open",
                schema: "backend",
                table: "lua_access_requests",
                columns: new[] { "script_id", "right" },
                unique: true,
                filter: "status IN ('Pending', 'Approved')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "lua_access_requests",
                schema: "backend");

            migrationBuilder.DropColumn(
                name: "run_as_user_id",
                schema: "backend",
                table: "lua_scripts");

            migrationBuilder.DropColumn(
                name: "run_as_user_name",
                schema: "backend",
                table: "lua_scripts");

            migrationBuilder.DropColumn(
                name: "run_as_user_id",
                schema: "backend",
                table: "lua_script_schedules");

            migrationBuilder.DropColumn(
                name: "run_as_user_name",
                schema: "backend",
                table: "lua_script_schedules");

            migrationBuilder.DropColumn(
                name: "run_as",
                schema: "backend",
                table: "lua_script_runs");
        }
    }
}
