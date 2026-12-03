using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Resources.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialResources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "resources");

            migrationBuilder.CreateTable(
                name: "outcomes",
                schema: "resources",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    TaskId = table.Column<string>(type: "text", nullable: false),
                    ProjectId = table.Column<string>(type: "text", nullable: false),
                    Terms = table.Column<string[]>(type: "text[]", nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outcomes", x => new { x.TenantId, x.TaskId });
                });

            migrationBuilder.CreateTable(
                name: "resources",
                schema: "resources",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    Id = table.Column<string>(type: "text", nullable: false),
                    ProjectId = table.Column<string>(type: "text", nullable: true),
                    Name = table.Column<string>(type: "text", nullable: false),
                    Type = table.Column<string>(type: "text", nullable: false),
                    Folder = table.Column<string>(type: "text", nullable: false),
                    Tags = table.Column<string[]>(type: "text[]", nullable: false),
                    Latest = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_resources", x => new { x.TenantId, x.Id });
                });

            migrationBuilder.CreateTable(
                name: "usage",
                schema: "resources",
                columns: table => new
                {
                    Id = table.Column<string>(type: "text", nullable: false),
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    TaskId = table.Column<string>(type: "text", nullable: false),
                    ResourceId = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Part = table.Column<string>(type: "text", nullable: true),
                    EstimatedTokens = table.Column<int>(type: "integer", nullable: false),
                    ActorId = table.Column<string>(type: "text", nullable: false),
                    ActorKind = table.Column<int>(type: "integer", nullable: false),
                    OccurredAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_usage", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "versions",
                schema: "resources",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    ResourceId = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Summary = table.Column<string>(type: "text", nullable: true),
                    EstimatedTokens = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_versions", x => new { x.TenantId, x.ResourceId, x.Version });
                    table.ForeignKey(
                        name: "FK_versions_resources_TenantId_ResourceId",
                        columns: x => new { x.TenantId, x.ResourceId },
                        principalSchema: "resources",
                        principalTable: "resources",
                        principalColumns: new[] { "TenantId", "Id" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "blobs",
                schema: "resources",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    ResourceId = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    ContentType = table.Column<string>(type: "text", nullable: false),
                    Bytes = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_blobs", x => new { x.TenantId, x.ResourceId, x.Version });
                    table.ForeignKey(
                        name: "FK_blobs_versions_TenantId_ResourceId_Version",
                        columns: x => new { x.TenantId, x.ResourceId, x.Version },
                        principalSchema: "resources",
                        principalTable: "versions",
                        principalColumns: new[] { "TenantId", "ResourceId", "Version" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "parts",
                schema: "resources",
                columns: table => new
                {
                    TenantId = table.Column<string>(type: "text", nullable: false),
                    ResourceId = table.Column<string>(type: "text", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    Key = table.Column<string>(type: "text", nullable: false),
                    Label = table.Column<string>(type: "text", nullable: false),
                    Position = table.Column<int>(type: "integer", nullable: false),
                    Text = table.Column<string>(type: "text", nullable: true),
                    Jpeg = table.Column<byte[]>(type: "bytea", nullable: true),
                    EstimatedTokens = table.Column<int>(type: "integer", nullable: false),
                    Query = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_parts", x => new { x.TenantId, x.ResourceId, x.Version, x.Key });
                    table.ForeignKey(
                        name: "FK_parts_versions_TenantId_ResourceId_Version",
                        columns: x => new { x.TenantId, x.ResourceId, x.Version },
                        principalSchema: "resources",
                        principalTable: "versions",
                        principalColumns: new[] { "TenantId", "ResourceId", "Version" },
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_resources_TenantId_ProjectId_Id",
                schema: "resources",
                table: "resources",
                columns: new[] { "TenantId", "ProjectId", "Id" });

            migrationBuilder.CreateIndex(
                name: "IX_usage_TenantId_ResourceId_OccurredAt",
                schema: "resources",
                table: "usage",
                columns: new[] { "TenantId", "ResourceId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_usage_TenantId_TaskId_ResourceId",
                schema: "resources",
                table: "usage",
                columns: new[] { "TenantId", "TaskId", "ResourceId" },
                unique: true,
                filter: "\"Part\" IS NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "blobs",
                schema: "resources");

            migrationBuilder.DropTable(
                name: "outcomes",
                schema: "resources");

            migrationBuilder.DropTable(
                name: "parts",
                schema: "resources");

            migrationBuilder.DropTable(
                name: "usage",
                schema: "resources");

            migrationBuilder.DropTable(
                name: "versions",
                schema: "resources");

            migrationBuilder.DropTable(
                name: "resources",
                schema: "resources");
        }
    }
}
