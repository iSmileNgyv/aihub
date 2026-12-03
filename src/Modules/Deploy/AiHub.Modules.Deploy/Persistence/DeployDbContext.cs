using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Deploy.Persistence;

internal sealed class DeployDbContext(DbContextOptions<DeployDbContext> options) : DbContext(options)
{
    public DbSet<EnvironmentRow> Environments => Set<EnvironmentRow>();
    public DbSet<DeploymentRow> Deployments => Set<DeploymentRow>();
    public DbSet<DeployLogRow> Logs => Set<DeployLogRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(DeployModule.Schema);
        model.Entity<EnvironmentRow>(environment =>
        {
            environment.ToTable("environments");
            environment.HasKey(x => x.Id);
            environment.HasIndex(x => new { x.TenantId, x.ProjectId, x.Name }).IsUnique();
            environment.HasIndex(x => new { x.TenantId, x.ServerId, x.Port });
            environment.Property(x => x.PreChecksJson).HasColumnType("jsonb");
            environment.Property(x => x.PipelineJson).HasColumnType("jsonb");
        });
        model.Entity<DeploymentRow>(deployment =>
        {
            deployment.ToTable("deployments");
            deployment.HasKey(x => x.Id);
            deployment.HasIndex(x => new { x.TenantId, x.ProjectId, x.CreatedAt });
            deployment.HasIndex(x => new { x.EnvironmentId, x.CreatedAt });
            deployment.HasIndex(x => new { x.Status, x.LeaseUntil });
            deployment.Property(x => x.ChecksJson).HasColumnType("jsonb");
            deployment.Property(x => x.ReleaseSourceJson).HasColumnType("jsonb");
            deployment.Property(x => x.StepsJson).HasColumnType("jsonb");
        });
        model.Entity<DeployLogRow>(log =>
        {
            log.ToTable("logs");
            log.HasKey(x => x.Id);
            log.Property(x => x.Id).ValueGeneratedOnAdd();
            log.HasIndex(x => new { x.DeploymentId, x.Id });
        });
        foreach (var property in model.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            property.SetColumnName(SnakeCase(property.Name));
        }
    }

    private static string SnakeCase(string name)
    {
        var builder = new System.Text.StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            if (char.IsUpper(name[i]) && i > 0)
            {
                builder.Append('_');
            }

            builder.Append(char.ToLowerInvariant(name[i]));
        }

        return builder.ToString();
    }
}

internal sealed class EnvironmentRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string Name { get; set; }
    public required string Kind { get; set; }
    public string? ServerId { get; set; }
    public string? TargetId { get; set; }
    public int Port { get; set; }
    public string? Url { get; set; }
    public string HealthPath { get; set; } = string.Empty;
    public bool AutoDeploy { get; set; }
    public bool Protected { get; set; }
    public string? DefaultSourceType { get; set; }
    public string? DefaultSourceName { get; set; }
    public string PreChecksJson { get; set; } = "[]";
    public string PipelineJson { get; set; } = "[]";
    public string? CurrentDeploymentId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
}

internal sealed class DeploymentRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string EnvironmentId { get; init; }
    public required string Kind { get; init; }
    public required string Status { get; set; }
    public required string RefType { get; init; }
    public required string RefName { get; init; }
    public string? Commit { get; set; }
    public string? Url { get; set; }
    public string? TargetId { get; init; }
    public string? RollbackOf { get; init; }
    public required string TriggeredBy { get; init; }
    public string Trigger { get; init; } = "manual";
    /// <summary><c>full</c> runs the whole pipeline; <c>instant</c> (a rollback) reuses a kept release directory.</summary>
    public string Mode { get; set; } = "full";
    public string? Error { get; set; }
    public string ChecksJson { get; set; } = "[]";
    public string? ReleaseSourceJson { get; set; }
    public string StepsJson { get; set; } = "[]";
    public bool ReleaseKept { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
}

internal sealed class DeployLogRow
{
    public long Id { get; set; }
    public required string DeploymentId { get; init; }
    public required string Step { get; init; }
    public required string Stream { get; init; }
    public required string Line { get; init; }
    public DateTimeOffset At { get; init; }
}
