using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Agents.Persistence;

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class AgentsDbContextFactory : IDesignTimeDbContextFactory<AgentsDbContext>
{
    public AgentsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<AgentsDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
                npg.MigrationsHistoryTable(AgentsModule.MigrationsHistoryTable, AgentsModule.Schema))
            .Options;
        return new AgentsDbContext(options);
    }
}
