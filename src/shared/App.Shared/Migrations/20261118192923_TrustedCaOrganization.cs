using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// Trust-store CAs get an owning organisation (<c>organization_id</c>): an external (AD / imported) CA bound to one
    /// authenticates and maps certificates only inside it. Existing rows keep null, i.e. stay platform CAs: Heimdall's own
    /// CAs always are, and an external CA stored before keeps today's behaviour (certificates map by exact, unambiguous
    /// names across organisations) until a system administrator binds it (<c>PUT trust-store/{id}/organization</c>).
    /// No data is changed.
    /// </summary>
    public partial class TrustedCaOrganization : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "trusted_ca_certificates",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "trusted_ca_certificates");
        }
    }
}
