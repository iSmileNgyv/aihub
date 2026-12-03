using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Models.Persistence;

/// <summary>Design-time factory used by <c>dotnet ef</c> only.</summary>
internal sealed class ModelsDbContextFactory : IDesignTimeDbContextFactory<ModelsDbContext>
{
    public ModelsDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ModelsDbContext>()
            .UseNpgsql("Host=localhost;Database=aihub_design", npg =>
                npg.MigrationsHistoryTable(ModelsModule.MigrationsHistoryTable, ModelsModule.Schema))
            .Options;
        return new ModelsDbContext(options);
    }
}
