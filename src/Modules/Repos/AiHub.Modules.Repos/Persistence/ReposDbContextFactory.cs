using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Repos.Persistence;

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class ReposDbContextFactory : IDesignTimeDbContextFactory<ReposDbContext>
{
    public ReposDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ReposDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
                npg.MigrationsHistoryTable(ReposModule.MigrationsHistoryTable, ReposModule.Schema))
            .Options;
        return new ReposDbContext(options);
    }
}
