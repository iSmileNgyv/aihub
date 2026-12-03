using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Tenancy.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class SharedAccessStepUp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "access_step_up",
                schema: "tenancy",
                columns: table => new
                {
                    scope = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    operation = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                    requires_step_up = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_access_step_up", x => new { x.scope, x.operation });
                });

            migrationBuilder.CreateTable(
                name: "access_step_up_challenges",
                schema: "tenancy",
                columns: table => new
                {
                    id = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    fingerprint = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_access_step_up_challenges", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_access_step_up_challenges_expires_at",
                schema: "tenancy",
                table: "access_step_up_challenges",
                column: "expires_at");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "access_step_up",
                schema: "tenancy");

            migrationBuilder.DropTable(
                name: "access_step_up_challenges",
                schema: "tenancy");
        }
    }
}
