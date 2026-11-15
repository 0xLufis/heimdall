using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace App.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TaskBoardPriorityAndSeverity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "priority",
                schema: "backend",
                table: "task_board_tasks",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Medium");

            migrationBuilder.AddColumn<string>(
                name: "severity",
                schema: "backend",
                table: "task_board_tasks",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Moderate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "priority",
                schema: "backend",
                table: "task_board_tasks");

            migrationBuilder.DropColumn(
                name: "severity",
                schema: "backend",
                table: "task_board_tasks");
        }
    }
}
