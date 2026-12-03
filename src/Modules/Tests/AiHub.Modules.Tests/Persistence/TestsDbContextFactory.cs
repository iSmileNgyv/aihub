using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace AiHub.Modules.Tests.Persistence;

internal sealed class TestsDbContextFactory : IDesignTimeDbContextFactory<TestsDbContext>
{
    public TestsDbContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<TestsDbContext>()
        .UseNpgsql("Host=localhost;Database=aihub_design").Options);
}
