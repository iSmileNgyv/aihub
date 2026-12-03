using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Repos.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "repos");

            migrationBuilder.CreateTable(
                name: "pull_requests",
                schema: "repos",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false),
                    number = table.Column<int>(type: "integer", nullable: false),
                    engine = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    source_branch = table.Column<string>(type: "text", nullable: false),
                    target_branch = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    opened_by_type = table.Column<string>(type: "text", nullable: false),
                    opened_by_id = table.Column<string>(type: "text", nullable: false),
                    opened_by_name = table.Column<string>(type: "text", nullable: true),
                    opened_automatically = table.Column<bool>(type: "boolean", nullable: false),
                    work_item_id = table.Column<string>(type: "text", nullable: true),
                    task_id = table.Column<string>(type: "text", nullable: true),
                    changes_requested = table.Column<bool>(type: "boolean", nullable: false),
                    merged_method = table.Column<string>(type: "text", nullable: true),
                    merged_commit = table.Column<string>(type: "text", nullable: true),
                    mergeable = table.Column<bool>(type: "boolean", nullable: false),
                    conflicts_json = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "[]"),
                    checks_json = table.Column<string>(type: "jsonb", nullable: false, defaultValue: "[]"),
                    checked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    merged_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    closed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pull_requests", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "task_branches",
                schema: "repos",
                columns: table => new
                {
                    task_id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false),
                    branch = table.Column<string>(type: "text", nullable: false),
                    base_branch = table.Column<string>(type: "text", nullable: false),
                    pull_request_id = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_task_branches", x => x.task_id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_pull_requests_project_id_number",
                schema: "repos",
                table: "pull_requests",
                columns: new[] { "project_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_pull_requests_task_id",
                schema: "repos",
                table: "pull_requests",
                column: "task_id");

            migrationBuilder.CreateIndex(
                name: "IX_pull_requests_tenant_id_project_id_state",
                schema: "repos",
                table: "pull_requests",
                columns: new[] { "tenant_id", "project_id", "state" });

            migrationBuilder.CreateIndex(
                name: "IX_task_branches_tenant_id_project_id",
                schema: "repos",
                table: "task_branches",
                columns: new[] { "tenant_id", "project_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pull_requests",
                schema: "repos");

            migrationBuilder.DropTable(
                name: "task_branches",
                schema: "repos");
        }
    }
}
