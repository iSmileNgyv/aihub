using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Tenancy.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class Invitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "expires_at",
                schema: "tenancy",
                table: "members",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "invitation_id",
                schema: "tenancy",
                table: "members",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "invited_by",
                schema: "tenancy",
                table: "members",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE tenancy.members
                SET invitation_id = 'inv_' || substring(id from 5),
                    expires_at = created_at + interval '7 days'
                WHERE status = 'Invited'
                """);

            migrationBuilder.CreateIndex(
                name: "IX_members_tenant_id_invitation_id",
                schema: "tenancy",
                table: "members",
                columns: new[] { "tenant_id", "invitation_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_members_tenant_id_invitation_id",
                schema: "tenancy",
                table: "members");

            migrationBuilder.DropColumn(
                name: "expires_at",
                schema: "tenancy",
                table: "members");

            migrationBuilder.DropColumn(
                name: "invitation_id",
                schema: "tenancy",
                table: "members");

            migrationBuilder.DropColumn(
                name: "invited_by",
                schema: "tenancy",
                table: "members");
        }
    }
}
