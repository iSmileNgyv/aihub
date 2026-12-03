using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Deploy.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class ReleaseSource : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "release_source_json",
                schema: "deploy",
                table: "deployments",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "release_source_json",
                schema: "deploy",
                table: "deployments");
        }
    }
}
