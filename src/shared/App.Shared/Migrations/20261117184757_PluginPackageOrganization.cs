using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// Plugin packages get an owning organisation (null = platform). Rows stored before stay platform plugins:
    /// readable and pushable by every tenant to its own client PCs, replaced or deleted only by platform administrators.
    /// </summary>
    public partial class PluginPackageOrganization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "plugin_packages",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_plugin_packages_organization_id",
                schema: "backend",
                table: "plugin_packages",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_plugin_packages_organization_id",
                schema: "backend",
                table: "plugin_packages");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "plugin_packages");
        }
    }
}
