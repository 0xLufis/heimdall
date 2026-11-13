using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class CertificateRevocation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "revocation_reason",
                schema: "backend",
                table: "client_certificates",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "revoked_at",
                schema: "backend",
                table: "client_certificates",
                type: "timestamp with time zone",
                nullable: true);

            // Certificates revoked before revocation times were recorded: the CRL / OCSP need a time.
            migrationBuilder.Sql(
                "UPDATE backend.client_certificates SET revoked_at = now(), revocation_reason = 'Unspecified' " +
                "WHERE status = 'Revoked' AND revoked_at IS NULL;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "revocation_reason",
                schema: "backend",
                table: "client_certificates");

            migrationBuilder.DropColumn(
                name: "revoked_at",
                schema: "backend",
                table: "client_certificates");
        }
    }
}
