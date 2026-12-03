using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Models.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class UserSubscriptions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "user_id",
                schema: "models",
                table: "pool_usage",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "subscription_plans",
                schema: "models",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    engines = table.Column<string[]>(type: "text[]", nullable: false),
                    max_tasks_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_tasks_per_month = table.Column<int>(type: "integer", nullable: true),
                    max_minutes_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_minutes_per_month = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_subscription_plans", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "user_subscriptions",
                schema: "models",
                columns: table => new
                {
                    user_id = table.Column<string>(type: "text", nullable: false),
                    plan_id = table.Column<string>(type: "text", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_user_subscriptions", x => x.user_id);
                    table.ForeignKey(
                        name: "FK_user_subscriptions_subscription_plans_plan_id",
                        column: x => x.plan_id,
                        principalSchema: "models",
                        principalTable: "subscription_plans",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_pool_usage_user_id_at",
                schema: "models",
                table: "pool_usage",
                columns: new[] { "user_id", "at" });

            migrationBuilder.CreateIndex(
                name: "IX_user_subscriptions_plan_id",
                schema: "models",
                table: "user_subscriptions",
                column: "plan_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "user_subscriptions",
                schema: "models");

            migrationBuilder.DropTable(
                name: "subscription_plans",
                schema: "models");

            migrationBuilder.DropIndex(
                name: "IX_pool_usage_user_id_at",
                schema: "models",
                table: "pool_usage");

            migrationBuilder.DropColumn(
                name: "user_id",
                schema: "models",
                table: "pool_usage");
        }
    }
}
