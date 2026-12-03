using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Models.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class PoolLimitPercent : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pool_settings",
                schema: "models");

            migrationBuilder.DropColumn(
                name: "max_minutes_per_day",
                schema: "models",
                table: "subscription_plans");

            migrationBuilder.DropColumn(
                name: "max_minutes_per_month",
                schema: "models",
                table: "subscription_plans");

            migrationBuilder.DropColumn(
                name: "max_tasks_per_day",
                schema: "models",
                table: "subscription_plans");

            migrationBuilder.DropColumn(
                name: "max_tasks_per_month",
                schema: "models",
                table: "subscription_plans");

            migrationBuilder.DropColumn(
                name: "max_minutes_per_day",
                schema: "models",
                table: "pool_rules");

            migrationBuilder.DropColumn(
                name: "max_minutes_per_month",
                schema: "models",
                table: "pool_rules");

            migrationBuilder.DropColumn(
                name: "max_tasks_per_day",
                schema: "models",
                table: "pool_rules");

            migrationBuilder.DropColumn(
                name: "max_tasks_per_month",
                schema: "models",
                table: "pool_rules");

            migrationBuilder.AddColumn<double>(
                name: "five_hour_delta_percent",
                schema: "models",
                table: "pool_usage",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "five_hour_start_percent",
                schema: "models",
                table: "pool_usage",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "weekly_delta_percent",
                schema: "models",
                table: "pool_usage",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "weekly_start_percent",
                schema: "models",
                table: "pool_usage",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "five_hour_resets_at",
                schema: "models",
                table: "model_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "five_hour_used_percent",
                schema: "models",
                table: "model_accounts",
                type: "double precision",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "observed_at",
                schema: "models",
                table: "model_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "weekly_resets_at",
                schema: "models",
                table: "model_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "weekly_used_percent",
                schema: "models",
                table: "model_accounts",
                type: "double precision",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "five_hour_delta_percent",
                schema: "models",
                table: "pool_usage");

            migrationBuilder.DropColumn(
                name: "five_hour_start_percent",
                schema: "models",
                table: "pool_usage");

            migrationBuilder.DropColumn(
                name: "weekly_delta_percent",
                schema: "models",
                table: "pool_usage");

            migrationBuilder.DropColumn(
                name: "weekly_start_percent",
                schema: "models",
                table: "pool_usage");

            migrationBuilder.DropColumn(
                name: "five_hour_resets_at",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "five_hour_used_percent",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "observed_at",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "weekly_resets_at",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "weekly_used_percent",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.AddColumn<int>(
                name: "max_minutes_per_day",
                schema: "models",
                table: "subscription_plans",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_minutes_per_month",
                schema: "models",
                table: "subscription_plans",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_tasks_per_day",
                schema: "models",
                table: "subscription_plans",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_tasks_per_month",
                schema: "models",
                table: "subscription_plans",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_minutes_per_day",
                schema: "models",
                table: "pool_rules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_minutes_per_month",
                schema: "models",
                table: "pool_rules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_tasks_per_day",
                schema: "models",
                table: "pool_rules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "max_tasks_per_month",
                schema: "models",
                table: "pool_rules",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "pool_settings",
                schema: "models",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    max_minutes_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_minutes_per_month = table.Column<int>(type: "integer", nullable: true),
                    max_tasks_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_tasks_per_month = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pool_settings", x => x.id);
                });
        }
    }
}
