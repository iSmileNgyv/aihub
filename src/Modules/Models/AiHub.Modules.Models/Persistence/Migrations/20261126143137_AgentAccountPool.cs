using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Models.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class AgentAccountPool : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "tenant_id",
                schema: "models",
                table: "model_accounts",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<string>(
                name: "auth_kind",
                schema: "models",
                table: "model_accounts",
                type: "text",
                nullable: false,
                defaultValue: "api_key");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "created_at",
                schema: "models",
                table: "model_accounts",
                type: "timestamp with time zone",
                nullable: false,
                defaultValueSql: "now()");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_used_at",
                schema: "models",
                table: "model_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "minutes_used",
                schema: "models",
                table: "model_accounts",
                type: "double precision",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.AddColumn<string>(
                name: "owner_user_id",
                schema: "models",
                table: "model_accounts",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "rate_limited_until",
                schema: "models",
                table: "model_accounts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "status",
                schema: "models",
                table: "model_accounts",
                type: "text",
                nullable: false,
                defaultValue: "active");

            migrationBuilder.AddColumn<long>(
                name: "use_count",
                schema: "models",
                table: "model_accounts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "pool_rules",
                schema: "models",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: true),
                    blocked = table.Column<bool>(type: "boolean", nullable: false),
                    max_tasks_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_tasks_per_month = table.Column<int>(type: "integer", nullable: true),
                    max_minutes_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_minutes_per_month = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pool_rules", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "pool_settings",
                schema: "models",
                columns: table => new
                {
                    id = table.Column<int>(type: "integer", nullable: false),
                    max_tasks_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_tasks_per_month = table.Column<int>(type: "integer", nullable: true),
                    max_minutes_per_day = table.Column<int>(type: "integer", nullable: true),
                    max_minutes_per_month = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pool_settings", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "pool_usage",
                schema: "models",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: true),
                    account_id = table.Column<string>(type: "text", nullable: false),
                    at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    minutes = table.Column<double>(type: "double precision", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_pool_usage", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_model_accounts_provider_status",
                schema: "models",
                table: "model_accounts",
                columns: new[] { "provider", "status" });

            migrationBuilder.CreateIndex(
                name: "IX_pool_rules_tenant_id_project_id",
                schema: "models",
                table: "pool_rules",
                columns: new[] { "tenant_id", "project_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_pool_usage_tenant_id_at",
                schema: "models",
                table: "pool_usage",
                columns: new[] { "tenant_id", "at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "pool_rules",
                schema: "models");

            migrationBuilder.DropTable(
                name: "pool_settings",
                schema: "models");

            migrationBuilder.DropTable(
                name: "pool_usage",
                schema: "models");

            migrationBuilder.DropIndex(
                name: "IX_model_accounts_provider_status",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "auth_kind",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "created_at",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "last_used_at",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "minutes_used",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "owner_user_id",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "rate_limited_until",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "status",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.DropColumn(
                name: "use_count",
                schema: "models",
                table: "model_accounts");

            migrationBuilder.AlterColumn<string>(
                name: "tenant_id",
                schema: "models",
                table: "model_accounts",
                type: "text",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }
    }
}
