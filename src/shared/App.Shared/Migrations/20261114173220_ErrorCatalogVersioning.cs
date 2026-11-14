using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class ErrorCatalogVersioning : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "content_hash",
                schema: "backend",
                table: "ticket_error_templates",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "current_version",
                schema: "backend",
                table: "ticket_error_templates",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<int>(
                name: "numeric_code",
                schema: "backend",
                table: "ticket_error_templates",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "error_catalog_revision",
                schema: "backend",
                table: "maintenance_tickets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "error_definition_id",
                schema: "backend",
                table: "maintenance_tickets",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "error_definition_version",
                schema: "backend",
                table: "maintenance_tickets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "error_resolution",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "reported_catalog_revision",
                schema: "backend",
                table: "maintenance_tickets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reported_error_name",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "reported_error_number",
                schema: "backend",
                table: "maintenance_tickets",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "reported_error_version",
                schema: "backend",
                table: "maintenance_tickets",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "error_catalog_revisions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_key = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    revision = table.Column<int>(type: "integer", nullable: false),
                    changed_definitions = table.Column<int>(type: "integer", nullable: false),
                    source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_error_catalog_revisions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "ticket_error_template_versions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    template_id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    version = table.Column<int>(type: "integer", nullable: false),
                    catalog_revision = table.Column<int>(type: "integer", nullable: false),
                    error_code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    numeric_code = table.Column<int>(type: "integer", nullable: true),
                    category = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    error_group = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    short_description = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    content_json = table.Column<string>(type: "jsonb", nullable: false),
                    content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    change_kind = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    is_retired = table.Column<bool>(type: "boolean", nullable: false),
                    valid_from = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_ticket_error_template_versions", x => x.id);
                });

            // Existing templates become version 1 of their catalog, at catalog revision 1 (one revision per organization
            // that has templates; '' is the shared catalog). The content snapshot uses ErrorDefinitionContent's keys;
            // the hash is left empty and computed from content_json by the application (ErrorCatalogVersioning), so
            // the first unchanged re-import after the migration records no new version.
            migrationBuilder.Sql(@"
INSERT INTO backend.error_catalog_revisions (id, organization_key, revision, changed_definitions, source, created_by, created_at)
SELECT gen_random_uuid(), COALESCE(t.organization_id, ''), 1, count(*), 'migration', 'migration', now()
FROM backend.ticket_error_templates t
GROUP BY COALESCE(t.organization_id, '');

INSERT INTO backend.ticket_error_template_versions
    (id, template_id, organization_id, version, catalog_revision, error_code, numeric_code, category, error_group,
     short_description, content_json, content_hash, change_kind, is_retired, valid_from, created_by)
SELECT gen_random_uuid(), t.id, t.organization_id, 1, 1, t.error_code, NULL, t.category, t.error_group, t.short_description,
       jsonb_build_object(
           'errorCode', t.error_code,
           'numericCode', NULL,
           'category', t.category,
           'errorGroup', t.error_group,
           'shortDescription', t.short_description,
           'detailedDescription', t.detailed_description,
           'targetKanbanState', t.target_kanban_state,
           'externalEscalationTarget', t.external_escalation_target,
           'defaultTags', COALESCE(t.default_tags, '[]'::jsonb),
           'sampleTelemetryKeys', COALESCE(t.sample_telemetry_keys, '[]'::jsonb),
           'affectedMachineTypes', COALESCE(t.affected_machine_types, '[]'::jsonb),
           'assignedTechnologies', COALESCE(t.assigned_technologies, '[]'::jsonb),
           'assignedMachineGroups', COALESCE(t.assigned_machine_groups, '[]'::jsonb),
           'assignedMachineIds', COALESCE(t.assigned_machine_ids, '[]'::jsonb),
           'sampleFbState', t.sample_fb_state_json),
       '', 'Migrated', false, t.updated_at, t.updated_by
FROM backend.ticket_error_templates t;

UPDATE backend.ticket_error_templates SET current_version = 1;");

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_templates_organization_id_numeric_code",
                schema: "backend",
                table: "ticket_error_templates",
                columns: new[] { "organization_id", "numeric_code" });

            migrationBuilder.CreateIndex(
                name: "ix_maintenance_tickets_error_definition_id_error_definition_ve",
                schema: "backend",
                table: "maintenance_tickets",
                columns: new[] { "error_definition_id", "error_definition_version" });

            migrationBuilder.CreateIndex(
                name: "ix_error_catalog_revisions_organization_key_revision",
                schema: "backend",
                table: "error_catalog_revisions",
                columns: new[] { "organization_key", "revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_organization_id_catalog_revi",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "organization_id", "catalog_revision" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_organization_id_error_code",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "organization_id", "error_code" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_organization_id_numeric_code",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "organization_id", "numeric_code" });

            migrationBuilder.CreateIndex(
                name: "ix_ticket_error_template_versions_template_id_version",
                schema: "backend",
                table: "ticket_error_template_versions",
                columns: new[] { "template_id", "version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "error_catalog_revisions",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "ticket_error_template_versions",
                schema: "backend");

            migrationBuilder.DropIndex(
                name: "ix_ticket_error_templates_organization_id_numeric_code",
                schema: "backend",
                table: "ticket_error_templates");

            migrationBuilder.DropIndex(
                name: "ix_maintenance_tickets_error_definition_id_error_definition_ve",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "content_hash",
                schema: "backend",
                table: "ticket_error_templates");

            migrationBuilder.DropColumn(
                name: "current_version",
                schema: "backend",
                table: "ticket_error_templates");

            migrationBuilder.DropColumn(
                name: "numeric_code",
                schema: "backend",
                table: "ticket_error_templates");

            migrationBuilder.DropColumn(
                name: "error_catalog_revision",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "error_definition_id",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "error_definition_version",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "error_resolution",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "reported_catalog_revision",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "reported_error_name",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "reported_error_number",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "reported_error_version",
                schema: "backend",
                table: "maintenance_tickets");
        }
    }
}
