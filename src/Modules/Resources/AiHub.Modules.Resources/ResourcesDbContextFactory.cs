using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Resources;

internal sealed class ResourcesDbContextFactory : IDesignTimeDbContextFactory<ResourcesDbContext>
{
    public ResourcesDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<ResourcesDbContext>()
        .UseNpgsql("Host=localhost;Database=aihub_design").Options);
}
