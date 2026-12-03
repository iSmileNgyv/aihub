using AiHub.Modules.Resources.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Resources;

internal sealed class ResourcesDbContext(DbContextOptions<ResourcesDbContext> options) : DbContext(options)
{
    public DbSet<ResourceRow> Resources => Set<ResourceRow>();
    public DbSet<ResourceVersion> Versions => Set<ResourceVersion>();
    public DbSet<ResourceBlob> Blobs => Set<ResourceBlob>();
    public DbSet<CachedPart> Parts => Set<CachedPart>();
    public DbSet<UsageRow> Usage => Set<UsageRow>();
    public DbSet<OutcomeRow> Outcomes => Set<OutcomeRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(ResourcesModule.Schema);
        model.Entity<ResourceRow>().ToTable("resources").HasKey(x => new { x.TenantId, x.Id });
        model.Entity<ResourceRow>().HasIndex(x => new { x.TenantId, x.ProjectId, x.Id });
        model.Entity<ResourceRow>().Property(x => x.Latest).IsConcurrencyToken();
        model.Entity<ResourceVersion>().ToTable("versions").HasKey(x => new { x.TenantId, x.ResourceId, x.Version });
        model.Entity<ResourceVersion>().HasOne<ResourceRow>().WithMany().HasForeignKey(x => new { x.TenantId, Id = x.ResourceId });
        model.Entity<ResourceBlob>().ToTable("blobs").HasKey(x => new { x.TenantId, x.ResourceId, x.Version });
        model.Entity<ResourceBlob>().HasOne<ResourceVersion>().WithOne().HasForeignKey<ResourceBlob>(x => new { x.TenantId, x.ResourceId, x.Version });
        model.Entity<CachedPart>().ToTable("parts").HasKey(x => new { x.TenantId, x.ResourceId, x.Version, x.Key });
        model.Entity<CachedPart>().HasOne<ResourceVersion>().WithMany().HasForeignKey(x => new { x.TenantId, x.ResourceId, x.Version });
        model.Entity<UsageRow>().ToTable("usage").HasKey(x => x.Id);
        model.Entity<UsageRow>().HasIndex(x => new { x.TenantId, x.TaskId, x.ResourceId }).IsUnique().HasFilter("\"Part\" IS NULL");
        model.Entity<UsageRow>().HasIndex(x => new { x.TenantId, x.ResourceId, x.OccurredAt });
        model.Entity<OutcomeRow>().ToTable("outcomes").HasKey(x => new { x.TenantId, x.TaskId });
    }
}

internal sealed class ResourceRow
{
    public required string TenantId { get; init; }
    public required string Id { get; init; }
    public string? ProjectId { get; init; }
    /// <summary>Null = workspace resource; otherwise the only user who can see it.</summary>
    public string? OwnerUserId { get; set; }
    public required string Name { get; init; }
    public required string Type { get; init; }
    public required string Folder { get; init; }
    public required string[] Tags { get; init; }
    public int Latest { get; set; }
}

internal sealed class ResourceVersion
{
    public required string TenantId { get; init; }
    public required string ResourceId { get; init; }
    public int Version { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public ResourceStatus Status { get; set; }
    public string? Summary { get; set; }
    public int EstimatedTokens { get; set; }
    public string? Error { get; set; }

    public ResourceCard Card(ResourceRow row) => new(row.Id, row.Name, row.Type, row.Folder, row.Tags, row.ProjectId,
        Version, Status, Summary, EstimatedTokens, CreatedAt, Error, row.OwnerUserId is null ? "workspace" : "personal");
}

internal sealed class ResourceBlob
{
    public required string TenantId { get; init; }
    public required string ResourceId { get; init; }
    public int Version { get; init; }
    public required string ContentType { get; init; }
    public required byte[] Bytes { get; init; }
}

internal sealed class CachedPart
{
    public required string TenantId { get; init; }
    public required string ResourceId { get; init; }
    public int Version { get; init; }
    public required string Key { get; init; }
    public required string Label { get; init; }
    public int Position { get; init; }
    public string? Text { get; init; }
    public byte[]? Jpeg { get; init; }
    public int EstimatedTokens { get; init; }
    public bool Query { get; init; }

    public ResourcePart View() => new(Key, Label, Text, Jpeg is null ? null : Convert.ToBase64String(Jpeg), EstimatedTokens);
}

internal sealed class UsageRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string TaskId { get; init; }
    public required string ResourceId { get; init; }
    public int Version { get; init; }
    public string? Part { get; init; }
    public int EstimatedTokens { get; init; }
    public required string ActorId { get; init; }
    public ResourceActor ActorKind { get; init; }
    public DateTimeOffset OccurredAt { get; init; }

    public ResourceUsage View() => new(Id, TaskId, ResourceId, Version, Part, EstimatedTokens, ActorId, ActorKind, OccurredAt);
}

internal sealed class OutcomeRow
{
    public required string TenantId { get; init; }
    public required string TaskId { get; init; }
    public required string ProjectId { get; init; }
    public required string[] Terms { get; init; }
    public ResourceOutcome Outcome { get; init; }
}
