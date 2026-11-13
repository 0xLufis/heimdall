using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class CommandEnvelopeSignatures : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "envelope_signature",
                schema: "backend",
                table: "queued_agent_commands",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "expires_at",
                schema: "backend",
                table: "queued_agent_commands",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "nonce",
                schema: "backend",
                table: "queued_agent_commands",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "target_machine_identifier",
                schema: "backend",
                table: "queued_agent_commands",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "envelope_signature",
                schema: "backend",
                table: "queued_agent_commands");

            migrationBuilder.DropColumn(
                name: "expires_at",
                schema: "backend",
                table: "queued_agent_commands");

            migrationBuilder.DropColumn(
                name: "nonce",
                schema: "backend",
                table: "queued_agent_commands");

            migrationBuilder.DropColumn(
                name: "target_machine_identifier",
                schema: "backend",
                table: "queued_agent_commands");
        }
    }
}
