using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Deploy.Persistence;

internal sealed class DeployDbContextFactory : IDesignTimeDbContextFactory<DeployDbContext>
{
    public DeployDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<DeployDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg => npg.MigrationsHistoryTable(DeployModule.MigrationsHistoryTable, DeployModule.Schema))
            .Options;
        return new DeployDbContext(options);
    }
}
