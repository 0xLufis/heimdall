using App.Shared.Data.DatabaseObjects;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// Audit rows (<c>audit_logs</c>) become append-only in the database: a trigger refuses every UPDATE, and every DELETE
    /// or TRUNCATE unless the transaction set <see cref="AuditLogAppendOnlyTrigger.RetentionSetting"/> to <c>on</c> (<c>set_config(..., true)</c>),
    /// which only the retention job (<c>RetentionSweeper</c>) and the dev seed's wipe do. Existing rows are not changed.
    /// </summary>
    public partial class AuditLogImmutability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AuditLogAppendOnlyTrigger.CreateSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(AuditLogAppendOnlyTrigger.DropSql);
        }
    }
}
