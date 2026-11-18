using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// Audit rows (<c>audit_logs</c>) become append-only in the database: a trigger refuses every UPDATE, and every DELETE
    /// or TRUNCATE unless the transaction set <see cref="RetentionSetting"/> to <c>on</c> (<c>set_config(..., true)</c>),
    /// which only the retention job (<c>RetentionSweeper</c>) and the dev seed's wipe do. Existing rows are not changed.
    /// </summary>
    public partial class AuditLogImmutability : Migration
    {
        /// <summary>Transaction-local setting that marks the audit retention job.</summary>
        public const string RetentionSetting = "heimdall.audit_retention";

        /// <summary>The function and the row and TRUNCATE triggers.</summary>
        public const string CreateTriggersSql = """
            CREATE OR REPLACE FUNCTION backend.audit_logs_immutable() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
              IF TG_OP IN ('DELETE', 'TRUNCATE') AND current_setting('heimdall.audit_retention', true) = 'on' THEN
                IF TG_OP = 'DELETE' THEN RETURN OLD; END IF;
                RETURN NULL;
              END IF;
              RAISE EXCEPTION 'audit_logs is append-only: % refused (only the retention job deletes audit rows)', TG_OP
                USING ERRCODE = 'insufficient_privilege';
            END
            $$;
            DROP TRIGGER IF EXISTS audit_logs_immutable_rows ON backend.audit_logs;
            CREATE TRIGGER audit_logs_immutable_rows BEFORE UPDATE OR DELETE ON backend.audit_logs
              FOR EACH ROW EXECUTE FUNCTION backend.audit_logs_immutable();
            DROP TRIGGER IF EXISTS audit_logs_immutable_truncate ON backend.audit_logs;
            CREATE TRIGGER audit_logs_immutable_truncate BEFORE TRUNCATE ON backend.audit_logs
              FOR EACH STATEMENT EXECUTE FUNCTION backend.audit_logs_immutable();
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(CreateTriggersSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER IF EXISTS audit_logs_immutable_truncate ON backend.audit_logs;
                DROP TRIGGER IF EXISTS audit_logs_immutable_rows ON backend.audit_logs;
                DROP FUNCTION IF EXISTS backend.audit_logs_immutable();
                """);
        }
    }
}
