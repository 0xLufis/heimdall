using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class CatalogueOrganization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_component_recipes_recipe_code",
                schema: "backend",
                table: "component_recipes");

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "technician_rules",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "shift_absences",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "delegation_recipes",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "component_recipes",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            // Existing rows become global (platform-owned), except machine dedications, which follow their machine.
            migrationBuilder.Sql(@"
UPDATE backend.technician_rules r
SET organization_id = i.organization_id
FROM backend.inventory_items i
WHERE r.scope_type = 'machine' AND r.target_id = i.id::text AND i.organization_id IS NOT NULL;");

            migrationBuilder.CreateIndex(
                name: "ix_technician_rules_organization_id",
                schema: "backend",
                table: "technician_rules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_shift_absences_organization_id",
                schema: "backend",
                table: "shift_absences",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_delegation_recipes_organization_id",
                schema: "backend",
                table: "delegation_recipes",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_component_recipes_organization_id_recipe_code",
                schema: "backend",
                table: "component_recipes",
                columns: new[] { "organization_id", "recipe_code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_technician_rules_organization_id",
                schema: "backend",
                table: "technician_rules");

            migrationBuilder.DropIndex(
                name: "ix_shift_absences_organization_id",
                schema: "backend",
                table: "shift_absences");

            migrationBuilder.DropIndex(
                name: "ix_delegation_recipes_organization_id",
                schema: "backend",
                table: "delegation_recipes");

            migrationBuilder.DropIndex(
                name: "ix_component_recipes_organization_id_recipe_code",
                schema: "backend",
                table: "component_recipes");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "technician_rules");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "shift_absences");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "delegation_recipes");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "component_recipes");

            migrationBuilder.CreateIndex(
                name: "ix_component_recipes_recipe_code",
                schema: "backend",
                table: "component_recipes",
                column: "recipe_code",
                unique: true);
        }
    }
}
