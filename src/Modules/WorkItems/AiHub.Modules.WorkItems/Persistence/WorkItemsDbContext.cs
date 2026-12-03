using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.WorkItems.Persistence;

internal sealed class WorkItemsDbContext(DbContextOptions<WorkItemsDbContext> options) : DbContext(options)
{
    public const string OrderCollation = "C";

    public DbSet<WorkItemRow> WorkItems => Set<WorkItemRow>();
    public DbSet<StatusRow> Statuses => Set<StatusRow>();
    public DbSet<SpaceRow> Spaces => Set<SpaceRow>();
    public DbSet<SprintRow> Sprints => Set<SprintRow>();
    public DbSet<CommentRow> Comments => Set<CommentRow>();
    public DbSet<ActivityRow> Activity => Set<ActivityRow>();
    public DbSet<SuggestionRow> Suggestions => Set<SuggestionRow>();
    public DbSet<CounterRow> Counters => Set<CounterRow>();

    public DbSet<PromptTemplateRow> PromptTemplates => Set<PromptTemplateRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(WorkItemsModule.Schema);

        model.Entity<WorkItemRow>(item =>
        {
            item.ToTable("work_items");
            item.HasKey(x => x.Id);
            item.Property(x => x.Checklist).HasColumnType("jsonb");
            item.Property(x => x.Rank).UseCollation(OrderCollation);
            item.HasIndex(x => new { x.TenantId, x.StatusId, x.Rank });
            item.HasIndex(x => new { x.TenantId, x.Number }).IsUnique();
            item.HasIndex(x => new { x.TenantId, x.ParentId });
            item.HasIndex(x => new { x.TenantId, x.AssigneeId });
            item.HasIndex(x => x.TaskId);
        });
        model.Entity<StatusRow>(status =>
        {
            status.ToTable("statuses");
            status.HasKey(x => x.Id);
            status.Ignore(x => x.System);
            status.HasIndex(x => new { x.TenantId, x.Key }).IsUnique().HasFilter("key IS NOT NULL");
        });
        model.Entity<SpaceRow>(space =>
        {
            space.ToTable("spaces");
            space.HasKey(x => x.Id);
            space.HasIndex(x => new { x.TenantId, x.OwnerId });
        });
        model.Entity<SprintRow>(sprint =>
        {
            sprint.ToTable("sprints");
            sprint.HasKey(x => x.Id);
            sprint.HasIndex(x => new { x.TenantId, x.ProjectId, x.State });
        });
        model.Entity<CommentRow>(comment =>
        {
            comment.ToTable("comments");
            comment.HasKey(x => x.Id);
            comment.HasIndex(x => new { x.WorkItemId, x.Id });
        });
        model.Entity<ActivityRow>(activity =>
        {
            activity.ToTable("activity");
            activity.HasKey(x => x.Id);
            activity.Property(x => x.Data).HasColumnType("jsonb");
            activity.HasIndex(x => new { x.WorkItemId, x.Id });
        });
        model.Entity<SuggestionRow>(suggestion =>
        {
            suggestion.ToTable("suggestions");
            suggestion.HasKey(x => x.Id);
            suggestion.Property(x => x.Evidence).HasColumnType("jsonb");
            suggestion.Property(x => x.Proposed).HasColumnType("jsonb");
            suggestion.HasIndex(x => new { x.TenantId, x.OwnerId, x.State });
            suggestion.HasIndex(x => new { x.TenantId, x.OwnerId, x.Fingerprint });
        });
        model.Entity<PromptTemplateRow>(template =>
        {
            template.ToTable("prompt_templates");
            template.HasKey(x => x.Id);
            template.Property(x => x.Name).HasMaxLength(200);
            template.HasIndex(x => new { x.TenantId, x.OwnerId, x.Id });
        });
        model.Entity<CounterRow>(counter =>
        {
            counter.ToTable("counters");
            counter.HasKey(x => x.TenantId);
        });

        foreach (var entity in model.Model.GetEntityTypes())
        {
            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(Snake(property.Name));
            }
        }
    }

    private static string Snake(string name) => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(name);
}

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class WorkItemsDbContextFactory : IDesignTimeDbContextFactory<WorkItemsDbContext>
{
    public WorkItemsDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<WorkItemsDbContext>()
        .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
            npg.MigrationsHistoryTable(WorkItemsModule.Migrations, WorkItemsModule.Schema)).Options);
}
