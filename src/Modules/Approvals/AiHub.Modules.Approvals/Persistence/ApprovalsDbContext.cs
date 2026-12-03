using System.Text.Json;
using AiHub.Modules.Approvals.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Approvals.Persistence;

internal sealed class ApprovalsDbContext(DbContextOptions<ApprovalsDbContext> options) : DbContext(options)
{
    public DbSet<ApprovalRow> Approvals => Set<ApprovalRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(ApprovalsModule.Schema);
        model.Entity<ApprovalRow>(row =>
        {
            row.ToTable("approvals");
            row.HasKey(x => x.Id);
            row.HasIndex(x => new { x.TenantId, x.Status, x.Id });
            row.Property(x => x.Status).IsConcurrencyToken();
            row.Property(x => x.Input).HasColumnType("jsonb");
        });
    }
}

internal sealed class ApprovalRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string TaskId { get; init; }
    public required string Tool { get; init; }
    public required string Risk { get; init; }
    public required string Input { get; set; }
    public required string Status { get; set; }
    public string? DecidedBy { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    public bool RequiresOtp() => Risk is ApprovalRisks.Money or ApprovalRisks.Destroy;

    public ApprovalSnapshot ToSnapshot() => new(Id, TaskId, Tool, Risk, JsonSerializer.Deserialize<JsonElement>(Input),
        Status, RequiresOtp(), DecidedBy, CreatedAt);
}

internal sealed class ApprovalsDbContextFactory : IDesignTimeDbContextFactory<ApprovalsDbContext>
{
    public ApprovalsDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<ApprovalsDbContext>()
        .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
            npg.MigrationsHistoryTable(ApprovalsModule.Migrations, ApprovalsModule.Schema)).Options);
}
