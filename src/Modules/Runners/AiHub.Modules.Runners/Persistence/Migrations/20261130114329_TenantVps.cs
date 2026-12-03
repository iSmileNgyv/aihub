using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Runners.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class TenantVps : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_vps_tenant_id_project_id",
                schema: "runners",
                table: "vps");

            migrationBuilder.RenameColumn(
                name: "project_id",
                schema: "runners",
                table: "vps",
                newName: "legacy_project_id");

            migrationBuilder.AlterColumn<string>(
                name: "legacy_project_id",
                schema: "runners",
                table: "vps",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<string>(
                name: "name",
                schema: "runners",
                table: "vps",
                type: "text",
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql("""
                UPDATE runners.vps AS vps
                SET name = COALESCE(NULLIF(regexp_replace(token.name, '^VPS · ', ''), ''), vps.id)
                FROM runners.enrollment_tokens AS token
                WHERE token.id = vps.enrollment_id;
                UPDATE runners.vps SET name = id WHERE name = '';
                ALTER TABLE runners.vps ALTER COLUMN name DROP DEFAULT;
                """);

            migrationBuilder.CreateIndex(
                name: "IX_vps_tenant_id",
                schema: "runners",
                table: "vps",
                column: "tenant_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_vps_tenant_id",
                schema: "runners",
                table: "vps");

            migrationBuilder.Sql("""
                DO $$
                BEGIN
                    IF EXISTS (SELECT FROM runners.vps WHERE legacy_project_id IS NULL) THEN
                        RAISE EXCEPTION 'Tenant-owned VPS entries cannot be converted to the legacy project-owned model.';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "name",
                schema: "runners",
                table: "vps");

            migrationBuilder.RenameColumn(
                name: "legacy_project_id",
                schema: "runners",
                table: "vps",
                newName: "project_id");

            migrationBuilder.AlterColumn<string>(
                name: "project_id",
                schema: "runners",
                table: "vps",
                type: "text",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_vps_tenant_id_project_id",
                schema: "runners",
                table: "vps",
                columns: new[] { "tenant_id", "project_id" },
                unique: true);
        }
    }
}
