using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tests.Persistence;

internal sealed class TestsDbContext(DbContextOptions<TestsDbContext> options) : DbContext(options)
{
    public DbSet<RunRow> Runs => Set<RunRow>();
    public DbSet<ArtifactRow> Artifacts => Set<ArtifactRow>();
    public DbSet<UploadGrant> Uploads => Set<UploadGrant>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(TestsModule.Schema);
        model.Entity<RunRow>(run =>
        {
            run.ToTable("runs");
            run.HasKey(x => x.Id);
            run.HasIndex(x => new { x.TenantId, x.ProjectId, x.Id });
            run.HasIndex(x => new { x.TenantId, x.ProjectId, x.TaskId });
            run.HasIndex(x => new { x.Status, x.LeaseUntil });
            run.Property(x => x.ResultJson).HasColumnType("jsonb");
        });
        model.Entity<ArtifactRow>(artifact =>
        {
            artifact.ToTable("artifacts");
            artifact.HasKey(x => x.Id);
            artifact.HasIndex(x => new { x.RunId, x.UploadKey, x.Slot }).IsUnique();
        });
        model.Entity<UploadGrant>(grant =>
        {
            grant.ToTable("upload_grants");
            grant.HasKey(x => x.Key);
            grant.HasIndex(x => x.ExpiresAt);
        });
        foreach (var property in model.Model.GetEntityTypes().SelectMany(entity => entity.GetProperties()))
            property.SetColumnName(JsonNamingPolicy.SnakeCaseLower.ConvertName(property.Name));
    }
}

internal sealed class RunRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string OwnerId { get; init; }
    public string? TaskId { get; init; }
    public required string Scenario { get; init; }
    public required string Name { get; init; }
    public required string Source { get; init; }
    public string? PreviewRef { get; init; }
    public string? Commit { get; init; }
    public bool Video { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public int Attempt { get; set; }
    public string? JobId { get; set; }
    public string? RunnerTenant { get; set; }
    public string Status { get; set; } = RunStates.Queued;
    public string? ResultJson { get; set; }
}

internal sealed class ArtifactRow
{
    public required string Id { get; init; }
    public required string RunId { get; init; }
    public required string UploadKey { get; init; }
    public required string Slot { get; init; }
    public required string ContentType { get; init; }
    public required byte[] Bytes { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class UploadGrant
{
    public required string Key { get; init; }
    public required string RunId { get; init; }
    public required byte[] Hash { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
    public bool Video { get; init; }
    public bool Inspection { get; init; }
}
