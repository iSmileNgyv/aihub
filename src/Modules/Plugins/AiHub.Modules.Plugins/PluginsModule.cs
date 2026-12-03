using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Features;
using AiHub.Modules.Plugins.Persistence;
using AiHub.Modules.Plugins.Runtime;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiHub.Modules.Plugins;

/// <summary>Generic plugin and hook system: plugins run outside the platform and extend it through hooks, agent tools, actions, deploy targets, settings and agent instructions.</summary>
public sealed class PluginsModule : IModule
{
    internal const string Schema = "plugins";
    internal const string MigrationsHistoryTable = "__ef_migrations_history";
    internal const string Tag = "Plugins";

    public string Name => "Plugins";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<PluginsDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema)));
        services.AddOptions<PluginOptions>().BindConfiguration(PluginOptions.SectionName);
        services.AddSingleton(PluginPermissions.Manifest);
        services.AddSingleton<PluginTransport>();
        services.AddSingleton<PluginVault>();
        services.AddScoped<PluginStore>();
        services.AddScoped<IPluginWorkspacePaths>(sp => sp.GetRequiredService<PluginStore>());
        services.AddScoped<SettingsService>();
        services.AddScoped<PluginActors>();
        services.AddScoped<HookDispatcher>();
        services.AddScoped<IPluginHooks>(sp => sp.GetRequiredService<HookDispatcher>());
        services.AddScoped<IPluginAgentExtensions, AgentExtensions>();
        services.AddScoped<IPluginDeployTargets, DeployTargets>();
        services.AddScoped<IPluginResourceTypes, ResourceTypes>();
        services.AddScoped<IPluginProjectLifecycle, ProjectLifecycle>();
        services.AddScoped<ActionService>();
        services.AddScoped<PluginAdmin>();
        services.AddScoped<IPluginMaintenance>(sp => sp.GetRequiredService<PluginAdmin>());
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(PluginsModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<PluginsDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
