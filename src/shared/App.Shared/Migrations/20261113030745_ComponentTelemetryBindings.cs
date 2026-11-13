using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class ComponentTelemetryBindings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "component_telemetry_bindings",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    machine_id = table.Column<Guid>(type: "uuid", nullable: false),
                    component_id = table.Column<Guid>(type: "uuid", nullable: false),
                    metric = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    label = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    unit = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    organization_id = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_component_telemetry_bindings", x => x.id);
                    table.ForeignKey(
                        name: "fk_component_telemetry_bindings_machine_components_component_id",
                        column: x => x.component_id,
                        principalSchema: "backend",
                        principalTable: "machine_components",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_component_telemetry_bindings_stations_machine_id",
                        column: x => x.machine_id,
                        principalSchema: "backend",
                        principalTable: "stations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_component_telemetry_bindings_component_id_metric",
                schema: "backend",
                table: "component_telemetry_bindings",
                columns: new[] { "component_id", "metric" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_component_telemetry_bindings_machine_id",
                schema: "backend",
                table: "component_telemetry_bindings",
                column: "machine_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "component_telemetry_bindings",
                schema: "backend");
        }
    }
}
