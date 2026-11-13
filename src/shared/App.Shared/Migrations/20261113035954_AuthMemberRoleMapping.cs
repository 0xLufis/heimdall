using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// Maps the existing Better-Auth column <c>auth.member.role</c> (the auth schema is created by the BFF and excluded
    /// from migrations), so the backend can enrol members; no schema change.
    /// </summary>
    public partial class AuthMemberRoleMapping : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {

        }
    }
}
