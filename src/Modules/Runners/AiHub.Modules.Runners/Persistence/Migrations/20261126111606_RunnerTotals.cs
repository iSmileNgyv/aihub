using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiHub.Modules.Runners.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class RunnerTotals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "disk_total_bytes",
                schema: "runners",
                table: "runners",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "disk_used_bytes",
                schema: "runners",
                table: "runners",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "mem_total_bytes",
                schema: "runners",
                table: "runners",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "mem_used_bytes",
                schema: "runners",
                table: "runners",
                type: "bigint",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "disk_total_bytes",
                schema: "runners",
                table: "runners");

            migrationBuilder.DropColumn(
                name: "disk_used_bytes",
                schema: "runners",
                table: "runners");

            migrationBuilder.DropColumn(
                name: "mem_total_bytes",
                schema: "runners",
                table: "runners");

            migrationBuilder.DropColumn(
                name: "mem_used_bytes",
                schema: "runners",
                table: "runners");
        }
    }
}
