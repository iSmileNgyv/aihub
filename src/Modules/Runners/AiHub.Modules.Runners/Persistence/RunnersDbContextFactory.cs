using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Runners.Persistence;

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class RunnersDbContextFactory : IDesignTimeDbContextFactory<RunnersDbContext>
{
    public RunnersDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<RunnersDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
                npg.MigrationsHistoryTable(RunnersModule.MigrationsHistoryTable, RunnersModule.Schema))
            .Options;
        return new RunnersDbContext(options);
    }
}
