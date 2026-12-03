using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Projects.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class RepositoryAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "provision_error_code",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "provisioned_by",
                schema: "projects",
                table: "projects",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "repository_credentials",
                schema: "projects",
                columns: table => new
                {
                    id = table.Column<string>(type: "text", nullable: false),
                    tenant_id = table.Column<string>(type: "text", nullable: false),
                    user_id = table.Column<string>(type: "text", nullable: true),
                    kind = table.Column<string>(type: "text", nullable: false),
                    target = table.Column<string>(type: "text", nullable: false),
                    public_key = table.Column<string>(type: "text", nullable: true),
                    protected_secret = table.Column<string>(type: "text", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_repository_credentials", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_repository_credentials_tenant_id_user_id_target",
                schema: "projects",
                table: "repository_credentials",
                columns: new[] { "tenant_id", "user_id", "target" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "repository_credentials",
                schema: "projects");

            migrationBuilder.DropColumn(
                name: "provision_error_code",
                schema: "projects",
                table: "projects");

            migrationBuilder.DropColumn(
                name: "provisioned_by",
                schema: "projects",
                table: "projects");
        }
    }
}
