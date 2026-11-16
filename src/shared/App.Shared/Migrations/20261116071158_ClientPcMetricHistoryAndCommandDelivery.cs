using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class ClientPcMetricHistoryAndCommandDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "created_by",
                schema: "backend",
                table: "queued_agent_commands",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "delivered_at",
                schema: "backend",
                table: "queued_agent_commands",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "result",
                schema: "backend",
                table: "queued_agent_commands",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "client_pc_metric_minutes",
                schema: "backend",
                columns: table => new
                {
                    client_pc_id = table.Column<Guid>(type: "uuid", nullable: false),
                    bucket_start = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    sample_count = table.Column<int>(type: "integer", nullable: false),
                    cpu_sum = table.Column<double>(type: "double precision", nullable: false),
                    cpu_count = table.Column<int>(type: "integer", nullable: false),
                    memory_sum = table.Column<double>(type: "double precision", nullable: false),
                    memory_count = table.Column<int>(type: "integer", nullable: false),
                    disk_free_bytes_sum = table.Column<double>(type: "double precision", nullable: false),
                    disk_free_count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_client_pc_metric_minutes", x => new { x.client_pc_id, x.bucket_start });
                });

            migrationBuilder.CreateIndex(
                name: "ix_client_pc_metric_minutes_bucket_start",
                schema: "backend",
                table: "client_pc_metric_minutes",
                column: "bucket_start");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "client_pc_metric_minutes",
                schema: "backend");

            migrationBuilder.DropColumn(
                name: "created_by",
                schema: "backend",
                table: "queued_agent_commands");

            migrationBuilder.DropColumn(
                name: "delivered_at",
                schema: "backend",
                table: "queued_agent_commands");

            migrationBuilder.DropColumn(
                name: "result",
                schema: "backend",
                table: "queued_agent_commands");
        }
    }
}
