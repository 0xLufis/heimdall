using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Heimdall.Shared.Migrations
{
    /// <inheritdoc />
    public partial class TaskBoardRelations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "assignee_user_id",
                schema: "backend",
                table: "task_board_tasks",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "task_board_comments",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    task_id = table.Column<Guid>(type: "uuid", nullable: false),
                    author_user_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    author_name = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    body = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    edited_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_board_comments", x => x.id);
                    table.ForeignKey(
                        name: "fk_task_board_comments_task_board_tasks_task_id",
                        column: x => x.task_id,
                        principalSchema: "backend",
                        principalTable: "task_board_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "task_board_task_dependencies",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    blocked_task_id = table.Column<Guid>(type: "uuid", nullable: false),
                    blocking_task_id = table.Column<Guid>(type: "uuid", nullable: false),
                    created_by = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_board_task_dependencies", x => x.id);
                    table.ForeignKey(
                        name: "fk_task_board_task_dependencies_task_board_tasks_blocked_task_",
                        column: x => x.blocked_task_id,
                        principalSchema: "backend",
                        principalTable: "task_board_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_task_board_task_dependencies_task_board_tasks_blocking_task",
                        column: x => x.blocking_task_id,
                        principalSchema: "backend",
                        principalTable: "task_board_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "task_board_mentions",
                schema: "backend",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    organization_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    task_id = table.Column<Guid>(type: "uuid", nullable: false),
                    comment_id = table.Column<Guid>(type: "uuid", nullable: true),
                    kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    target_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    label = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_task_board_mentions", x => x.id);
                    table.ForeignKey(
                        name: "fk_task_board_mentions_task_board_comments_comment_id",
                        column: x => x.comment_id,
                        principalSchema: "backend",
                        principalTable: "task_board_comments",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "fk_task_board_mentions_task_board_tasks_task_id",
                        column: x => x.task_id,
                        principalSchema: "backend",
                        principalTable: "task_board_tasks",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_task_board_tasks_assignee_user_id",
                schema: "backend",
                table: "task_board_tasks",
                column: "assignee_user_id");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_comments_organization_id",
                schema: "backend",
                table: "task_board_comments",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_comments_task_id_created_at",
                schema: "backend",
                table: "task_board_comments",
                columns: new[] { "task_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "ix_task_board_mentions_comment_id",
                schema: "backend",
                table: "task_board_mentions",
                column: "comment_id");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_mentions_kind_target_id",
                schema: "backend",
                table: "task_board_mentions",
                columns: new[] { "kind", "target_id" });

            migrationBuilder.CreateIndex(
                name: "ix_task_board_mentions_organization_id",
                schema: "backend",
                table: "task_board_mentions",
                column: "organization_id");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_mentions_task_id_comment_id",
                schema: "backend",
                table: "task_board_mentions",
                columns: new[] { "task_id", "comment_id" });

            migrationBuilder.CreateIndex(
                name: "ix_task_board_task_dependencies_blocked_task_id_blocking_task_",
                schema: "backend",
                table: "task_board_task_dependencies",
                columns: new[] { "blocked_task_id", "blocking_task_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_task_board_task_dependencies_blocking_task_id",
                schema: "backend",
                table: "task_board_task_dependencies",
                column: "blocking_task_id");

            migrationBuilder.CreateIndex(
                name: "ix_task_board_task_dependencies_organization_id",
                schema: "backend",
                table: "task_board_task_dependencies",
                column: "organization_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "task_board_mentions",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "task_board_task_dependencies",
                schema: "backend");

            migrationBuilder.DropTable(
                name: "task_board_comments",
                schema: "backend");

            migrationBuilder.DropIndex(
                name: "ix_task_board_tasks_assignee_user_id",
                schema: "backend",
                table: "task_board_tasks");

            migrationBuilder.DropColumn(
                name: "assignee_user_id",
                schema: "backend",
                table: "task_board_tasks");
        }
    }
}
