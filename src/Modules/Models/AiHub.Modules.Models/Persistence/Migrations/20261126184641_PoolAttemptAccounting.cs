using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Models.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class PoolAttemptAccounting : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "finished",
                schema: "models",
                table: "pool_usage",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "task_id",
                schema: "models",
                table: "pool_usage",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "finished",
                schema: "models",
                table: "pool_usage");

            migrationBuilder.DropColumn(
                name: "task_id",
                schema: "models",
                table: "pool_usage");
        }
    }
}
