using System.Text;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Repos.Persistence;

internal sealed class ReposDbContext(DbContextOptions<ReposDbContext> options) : DbContext(options)
{
    public DbSet<PullRequestRow> PullRequests => Set<PullRequestRow>();
    public DbSet<TaskBranchRow> TaskBranches => Set<TaskBranchRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(ReposModule.Schema);
        model.Entity<PullRequestRow>(pr =>
        {
            pr.ToTable("pull_requests");
            pr.HasKey(x => x.Id);
            pr.HasIndex(x => new { x.ProjectId, x.Number }).IsUnique();
            pr.HasIndex(x => new { x.TenantId, x.ProjectId, x.State });
            pr.HasIndex(x => x.TaskId);
            pr.Property(x => x.ConflictsJson).HasColumnType("jsonb").HasDefaultValue("[]");
            pr.Property(x => x.ChecksJson).HasColumnType("jsonb").HasDefaultValue("[]");
        });
        model.Entity<TaskBranchRow>(branch =>
        {
            branch.ToTable("task_branches");
            branch.HasKey(x => x.TaskId);
            branch.HasIndex(x => new { x.TenantId, x.ProjectId });
        });
        foreach (var property in model.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
        {
            property.SetColumnName(SnakeCase(property.Name));
        }
    }

    private static string SnakeCase(string name)
    {
        var builder = new StringBuilder();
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

internal static class PullRequestStates
{
    public const string Open = "open";
    public const string Merged = "merged";
    public const string Closed = "closed";
}

internal sealed class PullRequestRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required int Number { get; init; }
    public required string Engine { get; init; }
    public required string Title { get; set; }
    public string Description { get; set; } = string.Empty;
    public required string SourceBranch { get; init; }
    public required string TargetBranch { get; set; }
    public string State { get; set; } = PullRequestStates.Open;
    public required string OpenedByType { get; init; }
    public required string OpenedById { get; init; }
    public string? OpenedByName { get; init; }
    public bool OpenedAutomatically { get; init; }
    public string? WorkItemId { get; init; }
    public string? TaskId { get; init; }
    public bool ChangesRequested { get; set; }
    public string? MergedMethod { get; set; }
    public string? MergedCommit { get; set; }
    public bool Mergeable { get; set; }
    public string ConflictsJson { get; set; } = "[]";
    public string ChecksJson { get; set; } = "[]";
    public DateTimeOffset? CheckedAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? MergedAt { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
}

/// <summary>The branch a task works on and where it started.</summary>
internal sealed class TaskBranchRow
{
    public required string TaskId { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string Branch { get; init; }
    public required string BaseBranch { get; init; }
    public string? PullRequestId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
}
