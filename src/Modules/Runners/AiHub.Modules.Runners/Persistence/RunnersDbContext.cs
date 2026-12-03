using System.Text;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Runners.Persistence;

internal sealed class RunnersDbContext(DbContextOptions<RunnersDbContext> options) : DbContext(options)
{
    public DbSet<RunnerRow> Runners => Set<RunnerRow>();
    public DbSet<EnrollmentTokenRow> EnrollmentTokens => Set<EnrollmentTokenRow>();
    public DbSet<HubKeyRow> HubKeys => Set<HubKeyRow>();
    public DbSet<JobRow> Jobs => Set<JobRow>();
    public DbSet<JobEventRow> JobEvents => Set<JobEventRow>();
    public DbSet<MetricPointRow> MetricPoints => Set<MetricPointRow>();

    public DbSet<VpsRow> Vps => Set<VpsRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(RunnersModule.Schema);

        model.Entity<VpsRow>(vps =>
        {
            vps.ToTable("vps");
            vps.HasKey(x => x.Id);
            vps.HasIndex(x => x.TenantId);
        });
        model.Entity<RunnerRow>(runner =>
        {
            runner.ToTable("runners");
            runner.HasKey(x => x.Id);
            runner.Property(x => x.CapabilitiesJson).HasColumnType("jsonb");
            runner.HasIndex(x => new { x.TenantId, x.Id });
        });
        model.Entity<EnrollmentTokenRow>(token =>
        {
            token.ToTable("enrollment_tokens");
            token.HasKey(x => x.Id);
            token.HasIndex(x => x.TokenHash).IsUnique();
        });
        model.Entity<HubKeyRow>(key =>
        {
            key.ToTable("hub_keys");
            key.HasKey(x => x.Name);
        });
        model.Entity<JobRow>(job =>
        {
            job.ToTable("jobs");
            job.HasKey(x => x.Id);
            job.Property(x => x.InputJson).HasColumnType("jsonb");
            job.Property(x => x.CheckpointJson).HasColumnType("jsonb");
            job.Property(x => x.OutputJson).HasColumnType("jsonb");
            job.Property(x => x.ErrorJson).HasColumnType("jsonb");
            job.HasIndex(x => new { x.RunnerId, x.Status });
            job.HasIndex(x => new { x.TenantId, x.Id });
        });
        model.Entity<JobEventRow>(row =>
        {
            row.ToTable("job_events");
            row.HasKey(x => new { x.JobId, x.Attempt, x.Seq });
            row.Property(x => x.PayloadJson).HasColumnType("jsonb");
        });
        model.Entity<MetricPointRow>(point =>
        {
            point.ToTable("metric_points");
            point.HasKey(x => x.Id);
            point.Property(x => x.Id).ValueGeneratedOnAdd();
            point.HasIndex(x => new { x.RunnerId, x.At });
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

internal sealed class RunnerRow
{
    internal const string IdPrefix = "rnr";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string Name { get; set; }
    public required string Kind { get; init; }
    public required string Version { get; set; }
    public required string PublicKey { get; init; }
    public required string CapabilitiesJson { get; set; }
    public required string HostOs { get; init; }
    public required string HostArch { get; init; }
    public string? HostName { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LastSeenAt { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public int? LoadRunning { get; set; }
    public double? LoadCpu { get; set; }
    public double? LoadMem { get; set; }
    public long? LoadDiskFree { get; set; }
    public int? CpuCount { get; set; }
    public long? MemTotalBytes { get; set; }
    public long? MemUsedBytes { get; set; }
    public long? DiskTotalBytes { get; set; }
    public long? DiskUsedBytes { get; set; }
}

internal sealed class EnrollmentTokenRow
{
    internal const string IdPrefix = "ent";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string TokenHash { get; init; }
    public required string Kind { get; init; }
    public string? Name { get; init; }
    public required string CreatedBy { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? UsedAt { get; set; }
    public string? RunnerId { get; set; }
}

/// <summary>Hub-wide Ed25519 key pairs: <c>hub</c> signs jobs, <c>release</c> signs runner updates.</summary>
internal sealed class HubKeyRow
{
    public const string Hub = "hub";
    public const string Release = "release";

    public required string Name { get; init; }
    public required string PublicKey { get; init; }
    public required string PrivateKey { get; init; }
}

internal sealed class JobRow
{
    internal const string IdPrefix = "job";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string RunnerId { get; set; }
    public required string TaskId { get; init; }
    public required string Tool { get; init; }
    public int Attempt { get; set; } = 1;
    public required string Status { get; set; }
    public required string InputJson { get; init; }
    public string? CheckpointJson { get; set; }
    public bool Interactive { get; init; }
    public bool Pinned { get; init; }
    public int? TimeoutSeconds { get; init; }
    public DateTimeOffset Deadline { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? AcceptedAt { get; set; }
    public DateTimeOffset? FinishedAt { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public DateTimeOffset? NotBefore { get; set; }
    public string? OutputJson { get; set; }
    public string? ErrorJson { get; set; }
}

internal sealed class JobEventRow
{
    public required string JobId { get; init; }
    public int Attempt { get; init; }
    public long Seq { get; init; }
    public required string Type { get; init; }
    public required string PayloadJson { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}

internal sealed class MetricPointRow
{
    public long Id { get; set; }
    public required string RunnerId { get; init; }
    public DateTimeOffset At { get; init; }
    public double Cpu { get; init; }
    public double Mem { get; init; }
    public long DiskFree { get; init; }
    public int Running { get; init; }
}

internal sealed class VpsRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public string? LegacyProjectId { get; init; }
    public required string Name { get; init; }
    public required string HostId { get; init; }
    public required string HostTenantId { get; init; }
    public required string EnrollmentId { get; init; }
    public required string Size { get; init; }
    public int Cpus { get; init; }
    public int MemoryMib { get; init; }
    public int DiskGib { get; init; }
    public string Status { get; set; } = "provisioning";
    public string? JobId { get; set; }
    public string? Error { get; set; }
}
