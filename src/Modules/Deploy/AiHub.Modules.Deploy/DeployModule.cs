using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Deploy.Features;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Deploy.Pipeline;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;

namespace AiHub.Modules.Deploy;

/// <summary>Environments, deployments and rollbacks of a project's production-style releases on a server.</summary>
public sealed class DeployModule : IModule
{
    internal const string Schema = "deploy";
    internal const string MigrationsHistoryTable = "__ef_migrations_history";
    internal const string Tag = "Deploy";

    public string Name => "Deploy";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<DeployDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema)));
        services.AddOptions<DeployOptions>().BindConfiguration(DeployOptions.SectionName);
        services.AddScoped<DeployScope>();
        services.AddScoped<EnvironmentService>();
        services.AddScoped<DeploymentService>();
        services.AddScoped<PrecheckService>();
        services.AddScoped<StagingSuggestionHandler>();
        services.AddScoped<DeployLogsHandler>();
        services.AddScoped<StationExec>();
        services.AddScoped<PipelineRunner>();
        services.AddHostedService<DeployWorker>();
        services.ConfigureWolverine(options => options.Discovery.IncludeType<AutoDeploy.AutoDeployOnMergeHandler>());
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(DeployModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<DeployDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
