using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Tenancy.Persistence;

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class TenancyDbContextFactory : IDesignTimeDbContextFactory<TenancyDbContext>
{
    public TenancyDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<TenancyDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
                npg.MigrationsHistoryTable(TenancyConstants.MigrationsHistoryTable, TenancyConstants.Schema))
            .Options;
        return new TenancyDbContext(options);
    }
}
