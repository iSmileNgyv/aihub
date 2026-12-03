using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Projects.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class Runtime : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "runtime_detail_json",
                schema: "projects",
                table: "projects",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "runtime_lease_until",
                schema: "projects",
                table: "projects",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "runtime_work",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "sleep_due_at",
                schema: "projects",
                table: "projects",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_projects_runtime_work_runtime_lease_until",
                schema: "projects",
                table: "projects",
                columns: new[] { "runtime_work", "runtime_lease_until" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_projects_runtime_work_runtime_lease_until",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "runtime_detail_json",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "runtime_lease_until",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "runtime_work",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "sleep_due_at",
                schema: "projects",
                table: "projects");
        }
    }
}
