using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.WorkItems.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InboxFingerprint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "fingerprint",
                schema: "work_items",
                table: "suggestions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_seen_at",
                schema: "work_items",
                table: "suggestions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "occurrences",
                schema: "work_items",
                table: "suggestions",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateIndex(
                name: "IX_suggestions_tenant_id_owner_id_fingerprint",
                schema: "work_items",
                table: "suggestions",
                columns: new[] { "tenant_id", "owner_id", "fingerprint" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_suggestions_tenant_id_owner_id_fingerprint",
                schema: "work_items",
                table: "suggestions");

            migrationBuilder.DropColumn(
                name: "fingerprint",
                schema: "work_items",
                table: "suggestions");

            migrationBuilder.DropColumn(
                name: "last_seen_at",
                schema: "work_items",
                table: "suggestions");

            migrationBuilder.DropColumn(
                name: "occurrences",
                schema: "work_items",
                table: "suggestions");
        }
    }
}
