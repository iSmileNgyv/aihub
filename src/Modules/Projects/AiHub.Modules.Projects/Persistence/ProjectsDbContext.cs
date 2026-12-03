using System.Text;
using AiHub.Modules.Projects.EnvVars;
using AiHub.Modules.Projects.Provisioning;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Persistence;

internal sealed class ProjectsDbContext(DbContextOptions<ProjectsDbContext> options) : DbContext(options)
{
    public DbSet<TaskPreviewRow> TaskPreviews => Set<TaskPreviewRow>();
    public DbSet<ProjectRow> Projects => Set<ProjectRow>();
    public DbSet<PortAllocationRow> PortAllocations => Set<PortAllocationRow>();
    public DbSet<DetectionRow> Detections => Set<DetectionRow>();
    public DbSet<EnvVarRow> EnvVars => Set<EnvVarRow>();
    public DbSet<EnvAuditRow> EnvAudit => Set<EnvAuditRow>();
    public DbSet<Containers.ContainerAuditRow> ContainerAudit => Set<Containers.ContainerAuditRow>();
    public DbSet<RepositoryCredentialRow> RepositoryCredentials => Set<RepositoryCredentialRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(ProjectsModule.Schema);

        model.Entity<ProjectRow>(project =>
        {
            project.ToTable("projects");
            project.HasKey(x => x.Id);
            project.Property(x => x.TaskPreviewDb).HasDefaultValue(TaskPreviewDatabases.Shared);
            project.HasIndex(x => new { x.TenantId, x.Id });
            project.HasIndex(x => new { x.Work, x.LeaseUntil });
            project.HasIndex(x => new { x.RuntimeWork, x.RuntimeLeaseUntil });
            project.Property(x => x.RuntimeDetailJson).HasColumnType("jsonb").HasDefaultValue("{}");
            project.HasIndex(x => new { x.RunnerId, x.ArchivedAt });
        });
        model.Entity<TaskPreviewRow>(preview =>
        {
            preview.ToTable("task_previews");
            preview.HasKey(x => x.TaskId);
            preview.HasIndex(x => new { x.TenantId, x.ProjectId });
            preview.Property(x => x.DetailJson).HasColumnType("jsonb").HasDefaultValue("{}");
        });
        model.Entity<PortAllocationRow>(port =>
        {
            port.ToTable("port_allocations");
            port.HasKey(x => new { x.RunnerId, x.Port });
            port.HasIndex(x => x.ProjectId).IsUnique();
        });
        model.Entity<DetectionRow>(detection =>
        {
            detection.ToTable("detections");
            detection.HasKey(x => x.ProjectId);
            detection.Property(x => x.ServicesJson).HasColumnType("jsonb");
            detection.Property(x => x.LogJson).HasColumnType("jsonb");
            detection.Property(x => x.QuestionsJson).HasColumnType("jsonb");
        });

        model.Entity<EnvVarRow>(env =>
        {
            env.ToTable("env_vars");
            env.HasKey(x => x.Id);
            env.HasIndex(x => new { x.ProjectId, x.Environment, x.Name }).IsUnique();
        });
        model.Entity<EnvAuditRow>(audit =>
        {
            audit.ToTable("env_audit");
            audit.HasKey(x => x.Id);
            audit.HasIndex(x => new { x.ProjectId, x.At });
        });

        model.Entity<Containers.ContainerAuditRow>(audit =>
        {
            audit.ToTable("container_audit");
            audit.HasKey(x => x.Id);
            audit.HasIndex(x => new { x.ProjectId, x.At });
        });

        model.Entity<RepositoryCredentialRow>(credential =>
        {
            credential.ToTable("repository_credentials");
            credential.HasKey(x => x.Id);
            credential.HasIndex(x => new { x.TenantId, x.UserId, x.Target });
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

/// <summary>OpenAPI <c>ProjectRuntime.state</c> plus the additive <c>crashed</c>.</summary>
internal static class RuntimeStates
{
    public const string Running = "running";
    public const string Sleeping = "sleeping";
    public const string Stopped = "stopped";
    public const string Starting = "starting";
    public const string Crashed = "crashed";
}

internal static class RuntimeWorks
{
    public const string Start = "start";
    public const string Restart = "restart";
    public const string Sleep = "sleep";
    public const string Stop = "stop";
}

internal static class ProjectStatuses
{
    public const string Cloning = "cloning";
    public const string Detecting = "detecting";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

internal static class ProjectWork
{
    public const string Provision = "provision";
    public const string Detect = "detect";
}

internal static class ProfileStatuses
{
    public const string Detecting = "detecting";
    public const string Proposed = "proposed";
    public const string Confirmed = "confirmed";
}

internal static class VcsEngines
{
    public const string Git = "git";
    public const string ChronoVcs = "chronovcs";
}

internal static class SourceKinds
{
    public const string Git = "git";
    public const string ChronoVcs = "chronovcs";
    public const string Empty = "empty";
}

internal sealed class ProjectRow
{
    internal const string IdPrefix = "prj";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string Name { get; set; }
    public required string Engine { get; init; }
    public required string RunnerId { get; set; }
    public string? VpsId { get; set; }
    public string? ArtifactTargetPath { get; set; }
    public string? ArtifactTextRewriteJson { get; set; }
    public string? PreviewAddress { get; set; }
    public required string SourceKind { get; init; }
    public string? SourceUrl { get; init; }
    public string? SourceRef { get; init; }
    public string? ConnectionId { get; set; }
    public string? ProvisionedBy { get; set; }
    public string? ProvisionErrorCode { get; set; }
    public string? DefaultBranch { get; set; }
    public required string Status { get; set; }
    public string? StatusMessage { get; set; }
    public required string ProfileStatus { get; set; }
    public string? CloneJobId { get; set; }
    public string? Work { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempts { get; set; }
    public int Port { get; set; }
    public int? RamLimitMb { get; set; }
    public string? SleepAfter { get; set; }
    public string TaskPreviewDb { get; set; } = TaskPreviewDatabases.Shared;
    public string? PreviewRef { get; set; }
    public string? PreviewTaskId { get; set; }
    public string? PreviewBaseRef { get; set; }
    public bool PreviewCanSwitch { get; set; }
    public bool PreviewRestartPending { get; set; }
    public string RuntimeState { get; set; } = RuntimeStates.Stopped;

    /// <summary>Pending runtime action (<see cref="RuntimeWorks"/>); the runtime worker claims it with a lease, like <see cref="Work"/>.</summary>
    public string? RuntimeWork { get; set; }
    public DateTimeOffset? RuntimeLeaseUntil { get; set; }

    /// <summary>When an idle running project goes to sleep (last activity + <see cref="SleepAfter"/>); <c>null</c> means never.</summary>
    public DateTimeOffset? SleepDueAt { get; set; }

    /// <summary>Per-service status, the last log lines of crashed services and memory use (see <c>RuntimeDetail</c>).</summary>
    public string RuntimeDetailJson { get; set; } = "{}";
    public DateTimeOffset? LastActiveAt { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ArchivedAt { get; set; }
}

/// <summary>A preview port reserved on a server (runner); the first free one from 4200 is used.</summary>
internal sealed class PortAllocationRow
{
    public required string RunnerId { get; init; }
    public int Port { get; init; }
    public required string ProjectId { get; init; }
}

internal sealed class DetectionRow
{
    public required string ProjectId { get; init; }
    public required string Status { get; set; }
    public double Confidence { get; set; }
    public required string ConfigSource { get; set; }
    public required string ServicesJson { get; set; }
    public required string LogJson { get; set; }
    public required string QuestionsJson { get; set; }
    public DateTimeOffset ScannedAt { get; set; }
}

internal sealed class TaskPreviewRow
{
    public required string TaskId { get; init; }
    public required string ProjectId { get; init; }
    public required string TenantId { get; init; }
    public required string WorktreeId { get; init; }
    public int? Port { get; set; }
    public string? DatabaseMode { get; set; }
    public string State { get; set; } = RuntimeStates.Sleeping;
    public DateTimeOffset? SleepDueAt { get; set; }
    public DateTimeOffset? LastActiveAt { get; set; }
    public string DetailJson { get; set; } = "{}";
}

internal static class TaskPreviewDatabases
{
    public const string Shared = "shared";
    public const string Copy = "copy";
}
