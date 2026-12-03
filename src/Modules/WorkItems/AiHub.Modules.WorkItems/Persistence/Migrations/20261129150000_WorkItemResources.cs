using Microsoft.EntityFrameworkCore.Migrations;

namespace AiHub.Modules.WorkItems.Persistence.Migrations;

internal partial class WorkItemResources : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string[]>(
            name: "resource_ids", schema: "work_items", table: "work_items", type: "text[]", nullable: false,
            defaultValueSql: "ARRAY[]::text[]");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn(name: "resource_ids", schema: "work_items", table: "work_items");
}
