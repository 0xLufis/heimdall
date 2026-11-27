using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Heimdall.Shared.Migrations
{
    /// <inheritdoc />
    public partial class MqttDevicePins : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "mqtt_device_pins",
                schema: "backend",
                columns: table => new
                {
                    machine_identifier = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    pinned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    last_certificate_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    certificate_thumbprint = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_mqtt_device_pins", x => x.machine_identifier);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "mqtt_device_pins",
                schema: "backend");
        }
    }
}
