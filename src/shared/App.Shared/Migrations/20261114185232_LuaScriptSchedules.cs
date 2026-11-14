using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class LuaScriptSchedules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "lua_script_runs",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    script_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    trigger = table.Column<int>(type: "integer", nullable: false),
                    scheduled_for = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    status = table.Column<int>(type: "integer", nullable: false),
                    duration_ms = table.Column<long>(type: "bigint", nullable: false),
                    output = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                    error = table.Column<string>(type: "character varying(4000)", maxLength: 4000, nullable: true),
                    writes_applied = table.Column<int>(type: "integer", nullable: false),
                    instance_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    triggered_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lua_script_runs", x => x.id);
                    table.ForeignKey(
                        name: "fk_lua_script_runs_lua_scripts_script_id",
                        column: x => x.script_id,
                        principalSchema: "backend",
                        principalTable: "lua_scripts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "lua_script_schedules",
                schema: "backend",
                columns: table => new
                {
                    script_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    kind = table.Column<int>(type: "integer", nullable: false),
                    cron_expression = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    interval_seconds = table.Column<int>(type: "integer", nullable: true),
                    time_zone_id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    ends_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    missed_run_policy = table.Column<int>(type: "integer", nullable: false),
                    timeout_seconds = table.Column<int>(type: "integer", nullable: false),
                    target_station_ids_json = table.Column<string>(type: "text", nullable: true),
                    target_machine_group_ids_json = table.Column<string>(type: "text", nullable: true),
                    next_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_run_status = table.Column<int>(type: "integer", nullable: true),
                    lease_owner = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    version = table.Column<Guid>(type: "uuid", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_lua_script_schedules", x => x.script_id);
                    table.ForeignKey(
                        name: "fk_lua_script_schedules_lua_scripts_script_id",
                        column: x => x.script_id,
                        principalSchema: "backend",
                        principalTable: "lua_scripts",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_runs_organization_id",
                schema: "backend",
                table: "lua_script_runs",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_runs_script_id_started_at",
                schema: "backend",
                table: "lua_script_runs",
                columns: new[] { "script_id", "started_at" });

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_runs_started_at",
                schema: "backend",
                table: "lua_script_runs",
                column: "started_at");

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_schedules_enabled_next_run_at",
                schema: "backend",
                table: "lua_script_schedules",
                columns: new[] { "enabled", "next_run_at" });

            migrationBuilder.CreateIndex(
                name: "ix_lua_script_schedules_organization_id",
                schema: "backend",
                table: "lua_script_schedules",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "lua_script_runs",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "lua_script_schedules",
                schema: "backend");
        }
    }
}
