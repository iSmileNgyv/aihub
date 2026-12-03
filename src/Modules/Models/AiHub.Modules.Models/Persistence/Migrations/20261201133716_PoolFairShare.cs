using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Models.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class PoolFairShare : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "five_hour_share_percent",
                schema: "models",
                table: "subscription_plans",
                type: "double precision",
                nullable: false,
                defaultValue: 100.0);

            migrationBuilder.AddColumn<double>(
                name: "weekly_share_percent",
                schema: "models",
                table: "subscription_plans",
                type: "double precision",
                nullable: false,
                defaultValue: 100.0);

            migrationBuilder.CreateTable(
                name: "pool_settings",
                schema: "models",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    fair_share_threshold_percent = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pool_settings", x => x.id);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pool_settings",
                schema: "models");

            migrationBuilder.DropColumn(
                name: "five_hour_share_percent",
                schema: "models",
                table: "subscription_plans");

            migrationBuilder.DropColumn(
                name: "weekly_share_percent",
                schema: "models",
                table: "subscription_plans");
        }
    }
}
