using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Runners.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class ManagedVps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "pinned",
                schema: "runners",
                table: "jobs",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "vps",
                schema: "runners",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    project_id = table.Column<string>(type: "text", nullable: false),
                    host_id = table.Column<string>(type: "text", nullable: false),
                    host_tenant_id = table.Column<string>(type: "text", nullable: false),
                    enrollment_id = table.Column<string>(type: "text", nullable: false),
                    size = table.Column<string>(type: "text", nullable: false),
                    cpus = table.Column<int>(type: "integer", nullable: false),
                    memory_mib = table.Column<int>(type: "integer", nullable: false),
                    disk_gib = table.Column<int>(type: "integer", nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    job_id = table.Column<string>(type: "text", nullable: true),
                    error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_vps", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_vps_tenant_id_project_id",
                schema: "runners",
                table: "vps",
                columns: new[] { "tenant_id", "project_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "vps",
                schema: "runners");

            migrationBuilder.DropColumn(
                name: "pinned",
                schema: "runners",
                table: "jobs");
        }
    }
}
