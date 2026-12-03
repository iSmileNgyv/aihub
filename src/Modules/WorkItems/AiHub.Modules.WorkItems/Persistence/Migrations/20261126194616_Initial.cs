using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.WorkItems.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "work_items");

            migrationBuilder.CreateTable(
                name: "activity",
                schema: "work_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    work_item_id = table.Column<string>(type: "text", nullable: false),
                    actor_type = table.Column<string>(type: "text", nullable: false),
                    actor_id = table.Column<string>(type: "text", nullable: false),
                    kind = table.Column<string>(type: "text", nullable: false),
                    data = table.Column<string>(type: "jsonb", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_activity", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "comments",
                schema: "work_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    work_item_id = table.Column<string>(type: "text", nullable: false),
                    author_type = table.Column<string>(type: "text", nullable: false),
                    author_id = table.Column<string>(type: "text", nullable: false),
                    body = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_comments", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "counters",
                schema: "work_items",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    value = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_counters", x => x.tenant_id);
                });

            migrationBuilder.CreateTable(
                name: "spaces",
                schema: "work_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    owner_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    color = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_spaces", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "sprints",
                schema: "work_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: true),
                    name = table.Column<string>(type: "text", nullable: false),
                    goal = table.Column<string>(type: "text", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    starts_on = table.Column<DateOnly>(type: "date", nullable: false),
                    ends_on = table.Column<DateOnly>(type: "date", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sprints", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "statuses",
                schema: "work_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    category = table.Column<string>(type: "text", nullable: false),
                    color = table.Column<string>(type: "text", nullable: true),
                    position = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: true),
                    space_id = table.Column<string>(type: "text", nullable: true),
                    owner_id = table.Column<string>(type: "text", nullable: true),
                    key = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_statuses", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "suggestions",
                schema: "work_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    owner_id = table.Column<string>(type: "text", nullable: false),
                    source = table.Column<string>(type: "text", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: true),
                    task_id = table.Column<string>(type: "text", nullable: true),
                    evidence = table.Column<string>(type: "jsonb", nullable: false),
                    proposed = table.Column<string>(type: "jsonb", nullable: false),
                    state = table.Column<string>(type: "text", nullable: false),
                    work_item_id = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_suggestions", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "work_items",
                schema: "work_items",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    number = table.Column<long>(type: "bigint", nullable: false),
                    title = table.Column<string>(type: "text", nullable: false),
                    description = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: true),
                    sprint_id = table.Column<string>(type: "text", nullable: true),
                    space_id = table.Column<string>(type: "text", nullable: true),
                    parent_id = table.Column<string>(type: "text", nullable: true),
                    status_id = table.Column<string>(type: "text", nullable: false),
                    priority = table.Column<string>(type: "text", nullable: false),
                    labels = table.Column<string[]>(type: "text[]", nullable: false),
                    assignee_type = table.Column<string>(type: "text", nullable: true),
                    assignee_id = table.Column<string>(type: "text", nullable: true),
                    reporter_id = table.Column<string>(type: "text", nullable: false),
                    due_on = table.Column<DateOnly>(type: "date", nullable: true),
                    start_on = table.Column<DateOnly>(type: "date", nullable: true),
                    checklist = table.Column<string>(type: "jsonb", nullable: false),
                    rank = table.Column<string>(type: "text", nullable: false, collation: "C"),
                    task_id = table.Column<string>(type: "text", nullable: true),
                    pull_request_id = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    schedule_starts_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    schedule_duration_minutes = table.Column<int>(type: "integer", nullable: true),
                    schedule_recurrence = table.Column<string>(type: "text", nullable: true),
                    schedule_auto_start = table.Column<bool>(type: "boolean", nullable: false),
                    schedule_next_run_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    schedule_version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_work_items", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_activity_work_item_id_id",
                schema: "work_items",
                table: "activity",
                columns: new[] { "work_item_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_comments_work_item_id_id",
                schema: "work_items",
                table: "comments",
                columns: new[] { "work_item_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_spaces_tenant_id_owner_id",
                schema: "work_items",
                table: "spaces",
                columns: new[] { "tenant_id", "owner_id" });

            migrationBuilder.CreateIndex(
                name: "IX_sprints_tenant_id_project_id_state",
                schema: "work_items",
                table: "sprints",
                columns: new[] { "tenant_id", "project_id", "state" });

            migrationBuilder.CreateIndex(
                name: "IX_statuses_tenant_id_key",
                schema: "work_items",
                table: "statuses",
                columns: new[] { "tenant_id", "key" },
                unique: true,
                filter: "key IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_suggestions_tenant_id_owner_id_state",
                schema: "work_items",
                table: "suggestions",
                columns: new[] { "tenant_id", "owner_id", "state" });

            migrationBuilder.CreateIndex(
                name: "IX_work_items_task_id",
                schema: "work_items",
                table: "work_items",
                column: "task_id");

            migrationBuilder.CreateIndex(
                name: "IX_work_items_tenant_id_assignee_id",
                schema: "work_items",
                table: "work_items",
                columns: new[] { "tenant_id", "assignee_id" });

            migrationBuilder.CreateIndex(
                name: "IX_work_items_tenant_id_number",
                schema: "work_items",
                table: "work_items",
                columns: new[] { "tenant_id", "number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_work_items_tenant_id_parent_id",
                schema: "work_items",
                table: "work_items",
                columns: new[] { "tenant_id", "parent_id" });

            migrationBuilder.CreateIndex(
                name: "IX_work_items_tenant_id_status_id_rank",
                schema: "work_items",
                table: "work_items",
                columns: new[] { "tenant_id", "status_id", "rank" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "activity",
                schema: "work_items");

            migrationBuilder.DropTable(
                name: "comments",
                schema: "work_items");

            migrationBuilder.DropTable(
                name: "counters",
                schema: "work_items");

            migrationBuilder.DropTable(
                name: "spaces",
                schema: "work_items");

            migrationBuilder.DropTable(
                name: "sprints",
                schema: "work_items");

            migrationBuilder.DropTable(
                name: "statuses",
                schema: "work_items");

            migrationBuilder.DropTable(
                name: "suggestions",
                schema: "work_items");

            migrationBuilder.DropTable(
                name: "work_items",
                schema: "work_items");
        }
    }
}
