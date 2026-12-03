using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Projects.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class PreviewFollowing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "preview_base_ref",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "preview_can_switch",
                schema: "projects",
                table: "projects",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "preview_ref",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "preview_restart_pending",
                schema: "projects",
                table: "projects",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "preview_task_id",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "preview_base_ref",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "preview_can_switch",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "preview_ref",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "preview_restart_pending",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "preview_task_id",
                schema: "projects",
                table: "projects");
        }
    }
}
