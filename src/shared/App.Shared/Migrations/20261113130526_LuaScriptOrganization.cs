using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class LuaScriptOrganization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "lua_scripts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_lua_scripts_organization_id",
                schema: "backend",
                table: "lua_scripts",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_lua_scripts_organization_id",
                schema: "backend",
                table: "lua_scripts");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "lua_scripts");
        }
    }
}
