using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class SkillsAndTicketTemplatesTenancy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_skill_definitions_code",
                schema: "backend",
                table: "skill_definitions");

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "skill_definitions",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "personnel_skills",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ticket_error_templates",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    error_group = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    short_description = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    detailed_description = table.Column<string>(type: "text", nullable: false),
                    target_kanban_state = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    external_escalation_target = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    default_tags = table.Column<string>(type: "jsonb", nullable: false),
                    sample_telemetry_keys = table.Column<string>(type: "jsonb", nullable: false),
                    affected_machine_types = table.Column<string>(type: "jsonb", nullable: false),
                    assigned_technologies = table.Column<string>(type: "jsonb", nullable: false),
                    assigned_machine_groups = table.Column<string>(type: "jsonb", nullable: false),
                    assigned_machine_ids = table.Column<string>(type: "jsonb", nullable: false),
                    sample_fb_state_json = table.Column<string>(type: "jsonb", nullable: true),
                    updated_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_error_templates", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "ix_skill_definitions_organization_id_code",
                schema: "backend",
                table: "skill_definitions",
                columns: new[] { "organization_id", "code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_personnel_skills_organization_id",
                schema: "backend",
                table: "personnel_skills",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_templates_organization_id_error_code",
                schema: "backend",
                table: "ticket_error_templates",
                columns: new[] { "organization_id", "error_code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ticket_error_templates",
                schema: "backend");

            migrationBuilder.DropIndex(
                name: "ix_skill_definitions_organization_id_code",
                schema: "backend",
                table: "skill_definitions");

            migrationBuilder.DropIndex(
                name: "ix_personnel_skills_organization_id",
                schema: "backend",
                table: "personnel_skills");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "skill_definitions");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "personnel_skills");

            migrationBuilder.CreateIndex(
                name: "ix_skill_definitions_code",
                schema: "backend",
                table: "skill_definitions",
                column: "code",
                unique: true);
        }
    }
}
