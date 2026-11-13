using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class SecurityGroupMappingProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "approved_by",
                schema: "backend",
                table: "security_group_mappings",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "reason",
                schema: "backend",
                table: "security_group_mappings",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "requested_by",
                schema: "backend",
                table: "security_group_mappings",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source_system",
                schema: "backend",
                table: "security_group_mappings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "source_ticket_id",
                schema: "backend",
                table: "security_group_mappings",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "approved_by",
                schema: "backend",
                table: "security_group_mappings");

            migrationBuilder.DropColumn(
                name: "reason",
                schema: "backend",
                table: "security_group_mappings");

            migrationBuilder.DropColumn(
                name: "requested_by",
                schema: "backend",
                table: "security_group_mappings");

            migrationBuilder.DropColumn(
                name: "source_system",
                schema: "backend",
                table: "security_group_mappings");

            migrationBuilder.DropColumn(
                name: "source_ticket_id",
                schema: "backend",
                table: "security_group_mappings");
        }
    }
}
