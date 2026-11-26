using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Heimdall.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TicketClosingNote : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "closing_note_converter_id",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "closing_note_free_text",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(10000)",
                maxLength: 10000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "closing_note_immediate_action",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "closing_note_issue",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "closing_note_long_term_action",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "closing_note_recorded_at",
                schema: "backend",
                table: "maintenance_tickets",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "closing_note_recorded_by",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "closing_note_reviewed",
                schema: "backend",
                table: "maintenance_tickets",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "closing_note_root_cause",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(4000)",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "closing_note_source",
                schema: "backend",
                table: "maintenance_tickets",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            // Legacy resolution notes: the web app posted them as a comment "Resolution Summary: <text>". The newest such
            // comment of each ticket becomes its closing note's free text (source Manual, the comment's author and time).
            // The structured fields stay empty: nothing is guessed from the text. The comments themselves stay.
            migrationBuilder.Sql("""
                UPDATE backend.maintenance_tickets AS t
                SET closing_note_free_text = legacy.note,
                    closing_note_source = 'Manual',
                    closing_note_recorded_by = legacy.author,
                    closing_note_recorded_at = legacy.created_at
                FROM (
                    SELECT DISTINCT ON (c.maintenance_ticket_id)
                           c.maintenance_ticket_id,
                           left(btrim(substring(c.content FROM 21)), 10000) AS note,
                           c.author,
                           c.created_at
                    FROM backend.ticket_comments AS c
                    WHERE c.content LIKE 'Resolution Summary: %'
                    ORDER BY c.maintenance_ticket_id, c.created_at DESC
                ) AS legacy
                WHERE t.id = legacy.maintenance_ticket_id
                  AND t.closing_note_source IS NULL
                  AND legacy.note <> '';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "closing_note_converter_id",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_free_text",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_immediate_action",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_issue",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_long_term_action",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_recorded_at",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_recorded_by",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_reviewed",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_root_cause",
                schema: "backend",
                table: "maintenance_tickets");

            migrationBuilder.DropColumn(
                name: "closing_note_source",
                schema: "backend",
                table: "maintenance_tickets");
        }
    }
}
