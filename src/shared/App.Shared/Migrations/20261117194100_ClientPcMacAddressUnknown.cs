using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <summary>
    /// A client PC registered from PLC values before its agent's first system-info report has no MAC address yet: it is
    /// stored empty instead of the fixed placeholder <c>00:00:00:00:00:00</c>, which the unique MAC index allowed only once
    /// (every further PLC-first device failed to register). The index now covers only known MAC addresses, and the
    /// placeholder rows already stored become "not known".
    /// </summary>
    public partial class ClientPcMacAddressUnknown : Migration
    {
        /// <summary>The PLC path's old placeholder MAC address becomes "not known" (empty).</summary>
        public const string ClearPlaceholderMacAddressSql =
            "UPDATE backend.client_pcs SET mac_address = '' WHERE mac_address = '00:00:00:00:00:00';";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_client_pcs_mac_address",
                schema: "backend",
                table: "client_pcs");

            migrationBuilder.Sql(ClearPlaceholderMacAddressSql);

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_mac_address",
                schema: "backend",
                table: "client_pcs",
                column: "mac_address",
                unique: true,
                filter: "mac_address <> ''");
        }

        /// <inheritdoc />
        /// <remarks>Fails while more than one client PC has no MAC address (the unfiltered index allows one).</remarks>
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_client_pcs_mac_address",
                schema: "backend",
                table: "client_pcs");

            migrationBuilder.CreateIndex(
                name: "ix_client_pcs_mac_address",
                schema: "backend",
                table: "client_pcs",
                column: "mac_address",
                unique: true);
        }
    }
}
