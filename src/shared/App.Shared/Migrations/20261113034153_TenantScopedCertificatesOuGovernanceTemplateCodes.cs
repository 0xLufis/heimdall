using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TenantScopedCertificatesOuGovernanceTemplateCodes : Migration
    {
        /// <summary>
        /// Backfill certificate ownership: a client PC's organization; for certificates without a client PC
        /// (user certificates) the organization of the user whose e-mail is the common name, when that user
        /// belongs to exactly one organization. The auth schema belongs to the BFF and may not exist yet.
        /// Everything else stays organization-less (platform certificates, hidden from tenants).
        /// </summary>
        public const string CertificateOrganizationBackfillSql = """
            UPDATE backend.client_certificates c
            SET organization_id = p.organization_id
            FROM backend.client_pcs p
            WHERE c.client_pc_id = p.id AND c.organization_id IS NULL AND p.organization_id IS NOT NULL;

            DO $$
            BEGIN
                IF to_regclass('auth.member') IS NOT NULL AND to_regclass('auth."user"') IS NOT NULL THEN
                    UPDATE backend.client_certificates c
                    SET organization_id = m.organization_id
                    FROM auth."user" u
                    JOIN auth.member m ON m.user_id = u.id
                    WHERE c.client_pc_id IS NULL
                      AND c.organization_id IS NULL
                      AND lower(u.email) = lower(c.common_name)
                      AND (SELECT count(*) FROM auth.member m2 WHERE m2.user_id = u.id) = 1;
                END IF;
            END $$;
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_generic_templates_code",
                schema: "backend",
                table: "generic_templates");

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "ou_certificate_rules",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "client_certificates",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "organization_id",
                schema: "backend",
                table: "ad_ou_governances",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.Sql(CertificateOrganizationBackfillSql);

            migrationBuilder.CreateIndex(
                name: "ix_ou_certificate_rules_organization_id",
                schema: "backend",
                table: "ou_certificate_rules",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_code",
                schema: "backend",
                table: "generic_templates",
                column: "code");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_organization_id_code",
                schema: "backend",
                table: "generic_templates",
                columns: new[] { "organization_id", "code" },
                unique: true)
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "ix_client_certificates_organization_id",
                schema: "backend",
                table: "client_certificates",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_ou_certificate_rules_organization_id",
                schema: "backend",
                table: "ou_certificate_rules");

            migrationBuilder.DropIndex(
                name: "ix_generic_templates_code",
                schema: "backend",
                table: "generic_templates");

            migrationBuilder.DropIndex(
                name: "ix_generic_templates_organization_id_code",
                schema: "backend",
                table: "generic_templates");

            migrationBuilder.DropIndex(
                name: "ix_client_certificates_organization_id",
                schema: "backend",
                table: "client_certificates");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "ou_certificate_rules");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "client_certificates");

            migrationBuilder.DropColumn(
                name: "organization_id",
                schema: "backend",
                table: "ad_ou_governances");

            migrationBuilder.CreateIndex(
                name: "ix_generic_templates_code",
                schema: "backend",
                table: "generic_templates",
                column: "code",
                unique: true);
        }
    }
}
