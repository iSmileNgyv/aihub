using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Projects.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class ManagedServerSelection : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "vps_id",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: true);

            // The host migrates Runners before Projects. Only migrate same-tenant associations.
            migrationBuilder.Sql("""
                UPDATE projects.projects AS project
                SET vps_id = vps.id
                FROM runners.vps AS vps
                WHERE project.tenant_id = vps.tenant_id AND project.id = vps.legacy_project_id;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "vps_id",
                schema: "projects",
                table: "projects");
        }
    }
}
