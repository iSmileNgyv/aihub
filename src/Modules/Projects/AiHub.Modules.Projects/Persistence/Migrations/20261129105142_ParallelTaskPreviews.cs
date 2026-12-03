using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Projects.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class ParallelTaskPreviews : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "task_preview_db",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: false,
                defaultValue: "shared");

            migrationBuilder.CreateTable(
                name: "task_previews",
                schema: "projects",
                columns: table => new
                {
                    task_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    worktree_id = table.Column<string>(type: "text", nullable: false),
                    port = table.Column<int>(type: "integer", nullable: true),
                    database_mode = table.Column<string>(type: "text", nullable: true),
                    state = table.Column<string>(type: "text", nullable: false),
                    sleep_due_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_active_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    detail_json = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "{}")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_previews", x => x.task_id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_task_previews_tenant_id_project_id",
                schema: "projects",
                table: "task_previews",
                columns: new[] { "tenant_id", "project_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "task_previews",
                schema: "projects");

            migrationBuilder.DropColumn(
                name: "task_preview_db",
                schema: "projects",
                table: "projects");
        }
    }
}
