using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Resources.Contracts;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.Resources;

public sealed class ResourcesModule : IModule
{
    internal const string Schema = "resources";
    internal const string History = "__ef_migrations_history";
    public string Name => "Resources";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContextWithWolverineIntegration<ResourcesDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), pg => pg.MigrationsHistoryTable(History, Schema)));
        services.AddSingleton(ResourcePermissions.Manifest);
        services.AddOptions<ResourceOptions>().BindConfiguration("Resources");
        services.AddDataProtection();
        services.AddScoped<ResourceLibrary>();
        services.AddScoped<MediaProcessing>();
        services.AddScoped<ResourceProcessing>();
        services.AddScoped<TaskResources>();
        services.AddScoped<ITaskResources>(sp => sp.GetRequiredService<TaskResources>());
        services.ConfigureWolverine(options =>
        {
            const string queue = "resources-processing";
            options.Discovery.IncludeType<ResourceMessageHandlers.ProcessResourceHandler>();
            options.PublishMessage<ProcessResource>().ToLocalQueue(queue).UseDurableInbox();
        });
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(ResourcesModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ResourcesDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
