using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Projects.Persistence;

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class ProjectsDbContextFactory : IDesignTimeDbContextFactory<ProjectsDbContext>
{
    public ProjectsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ProjectsDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
                npg.MigrationsHistoryTable(ProjectsModule.MigrationsHistoryTable, ProjectsModule.Schema))
            .Options;
        return new ProjectsDbContext(options);
    }
}
