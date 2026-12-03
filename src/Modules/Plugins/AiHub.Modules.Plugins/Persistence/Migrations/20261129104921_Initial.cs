using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Plugins.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class Initial : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "plugins");

            migrationBuilder.CreateTable(
                name: "audit",
                schema: "plugins",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    install_id = table.Column<string>(type: "text", nullable: false),
                    plugin_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    action = table.Column<string>(type: "text", nullable: false),
                    actor = table.Column<string>(type: "text", nullable: true),
                    status = table.Column<string>(type: "text", nullable: true),
                    decision = table.Column<string>(type: "text", nullable: true),
                    reason = table.Column<string>(type: "text", nullable: true),
                    attempt = table.Column<int>(type: "integer", nullable: true),
                    duration_ms = table.Column<int>(type: "integer", nullable: true),
                    idempotency_key = table.Column<string>(type: "text", nullable: true),
                    detail_json = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "grants",
                schema: "plugins",
                columns: table => new
                {
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false),
                    install_id = table.Column<string>(type: "text", nullable: false),
                    action_key = table.Column<string>(type: "text", nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_grants", x => new { x.tenant_id, x.user_id, x.project_id, x.install_id, x.action_key });
                });

            migrationBuilder.CreateTable(
                name: "installs",
                schema: "plugins",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    plugin_id = table.Column<string>(type: "text", nullable: false),
                    name = table.Column<string>(type: "text", nullable: false),
                    version = table.Column<string>(type: "text", nullable: false),
                    publisher = table.Column<string>(type: "text", nullable: false),
                    manifest_url = table.Column<string>(type: "text", nullable: false),
                    manifest_json = table.Column<string>(type: "text", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    protected_signing_secret = table.Column<string>(type: "text", nullable: false),
                    installed_by = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_installs", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "project_enables",
                schema: "plugins",
                columns: table => new
                {
                    install_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    enabled = table.Column<bool>(type: "boolean", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_project_enables", x => new { x.install_id, x.project_id });
                });

            migrationBuilder.CreateTable(
                name: "settings",
                schema: "plugins",
                columns: table => new
                {
                    install_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    values_json = table.Column<string>(type: "text", nullable: false),
                    protected_secrets = table.Column<string>(type: "text", nullable: false),
                    updated_by = table.Column<string>(type: "text", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_settings", x => new { x.install_id, x.project_id });
                });

            migrationBuilder.CreateIndex(
                name: "IX_audit_tenant_id_install_id_created_at",
                schema: "plugins",
                table: "audit",
                columns: new[] { "tenant_id", "install_id", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_installs_tenant_id_plugin_id",
                schema: "plugins",
                table: "installs",
                columns: new[] { "tenant_id", "plugin_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_project_enables_tenant_id_project_id",
                schema: "plugins",
                table: "project_enables",
                columns: new[] { "tenant_id", "project_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "audit",
                schema: "plugins");

            migrationBuilder.DropTable(
                name: "grants",
                schema: "plugins");

            migrationBuilder.DropTable(
                name: "installs",
                schema: "plugins");

            migrationBuilder.DropTable(
                name: "project_enables",
                schema: "plugins");

            migrationBuilder.DropTable(
                name: "settings",
                schema: "plugins");
        }
    }
}
