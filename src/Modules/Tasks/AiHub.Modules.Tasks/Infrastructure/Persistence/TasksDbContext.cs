using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Tasks.Infrastructure.Persistence;

internal sealed class TasksDbContext(DbContextOptions<TasksDbContext> options) : DbContext(options)
{
    internal const string EventsPrimaryKey = "PK_events";

    public DbSet<TaskSaga> Tasks => Set<TaskSaga>();
    public DbSet<TaskEventRow> Events => Set<TaskEventRow>();
    public DbSet<TaskFileRow> Files => Set<TaskFileRow>();
    public DbSet<TaskTestRow> Tests => Set<TaskTestRow>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(TasksModule.Schema);
        model.Entity<TaskSaga>(e =>
        {
            e.ToTable("tasks");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.TenantId, x.Id });
            e.HasIndex(x => new { x.TenantId, x.ProjectId, x.Id });
            e.Property(x => x.Status).HasConversion<string>();
            e.Property(x => x.StopReason).HasConversion<string>();
            e.Property(x => x.Definition).HasColumnType("jsonb");
            e.Property(x => x.PendingApproval).HasColumnType("jsonb");
            e.Property(x => x.ApprovedInput).HasColumnType("jsonb");
            e.Property(x => x.Execution).HasColumnType("jsonb");
            e.Property(x => x.Version).IsConcurrencyToken();
        });

        model.Entity<TaskEventRow>(e =>
        {
            e.ToTable("events");
            e.HasKey(x => new { x.TaskId, x.Seq });
            e.HasIndex(x => new { x.TaskId, x.Id }).IsUnique();
            e.HasOne<TaskSaga>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.Property(x => x.Approval).HasColumnType("jsonb");
        });

        model.Entity<TaskFileRow>(e =>
        {
            e.ToTable("files");
            e.HasKey(x => new { x.TaskId, x.Path });
            e.HasOne<TaskSaga>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Diff).HasColumnType("jsonb");
        });

        model.Entity<TaskTestRow>(e =>
        {
            e.ToTable("tests");
            e.HasKey(x => new { x.TaskId, x.Id });
            e.HasOne<TaskSaga>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Data).HasColumnType("jsonb");
        });
    }
}

internal sealed class TasksDbContextFactory : IDesignTimeDbContextFactory<TasksDbContext>
{
    public TasksDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<TasksDbContext>()
        .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
            npg.MigrationsHistoryTable(TasksModule.Migrations, TasksModule.Schema)).Options);
}
