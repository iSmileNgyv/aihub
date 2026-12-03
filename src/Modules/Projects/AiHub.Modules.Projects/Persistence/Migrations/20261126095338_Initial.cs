using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Projects.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "projects");

            migrationBuilder.CreateTable(
                name: "detections",
                schema: "projects",
                columns: table => new
                {
                    project_id = table.Column<string>(type: "text", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    confidence = table.Column<double>(type: "double precision", nullable: false),
                    config_source = table.Column<string>(type: "text", nullable: false),
                    services_json = table.Column<string>(type: "jsonb", nullable: false),
                    log_json = table.Column<string>(type: "jsonb", nullable: false),
                    questions_json = table.Column<string>(type: "jsonb", nullable: false),
                    scanned_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_detections", x => x.project_id);
                });

            migrationBuilder.CreateTable(
                name: "port_allocations",
                schema: "projects",
                columns: table => new
                {
                    runner_id = table.Column<string>(type: "text", nullable: false),
                    port = table.Column<int>(type: "integer", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_port_allocations", x => new { x.runner_id, x.port });
                });

            migrationBuilder.CreateTable(
                name: "projects",
                schema: "projects",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    engine = table.Column<string>(type: "text", nullable: false),
                    runner_id = table.Column<string>(type: "text", nullable: false),
                    source_kind = table.Column<string>(type: "text", nullable: false),
                    source_url = table.Column<string>(type: "text", nullable: true),
                    source_ref = table.Column<string>(type: "text", nullable: true),
                    connection_id = table.Column<string>(type: "text", nullable: true),
                    default_branch = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: false),
                    status_message = table.Column<string>(type: "text", nullable: true),
                    profile_status = table.Column<string>(type: "text", nullable: false),
                    clone_job_id = table.Column<string>(type: "text", nullable: true),
                    work = table.Column<string>(type: "text", nullable: true),
                    lease_until = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    attempts = table.Column<int>(type: "integer", nullable: false),
                    port = table.Column<int>(type: "integer", nullable: false),
                    ram_limit_mb = table.Column<int>(type: "integer", nullable: true),
                    sleep_after = table.Column<string>(type: "text", nullable: true),
                    runtime_state = table.Column<string>(type: "text", nullable: false),
                    last_active_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    archived_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_projects", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_port_allocations_project_id",
                schema: "projects",
                table: "port_allocations",
                column: "project_id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_projects_runner_id_archived_at",
                schema: "projects",
                table: "projects",
                columns: new[] { "runner_id", "archived_at" });

            migrationBuilder.CreateIndex(
                name: "IX_projects_tenant_id_id",
                schema: "projects",
                table: "projects",
                columns: new[] { "tenant_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_projects_work_lease_until",
                schema: "projects",
                table: "projects",
                columns: new[] { "work", "lease_until" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "detections",
                schema: "projects");

            migrationBuilder.DropTable(
                name: "port_allocations",
                schema: "projects");

            migrationBuilder.DropTable(
                name: "projects",
                schema: "projects");
        }
    }
}
