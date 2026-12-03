using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Features;
using AiHub.Modules.Agents.Features.CreateAgent;
using AiHub.Modules.Agents.Features.ListAgents;
using AiHub.Modules.Agents.Features.Permissions;
using AiHub.Modules.Agents.Features.UpdateAgent;
using AiHub.Modules.Agents.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace AiHub.Modules.Agents;

public sealed class AgentsModule : IModule
{
    internal const string Schema = "agents";
    internal const string MigrationsHistoryTable = "__ef_migrations_history";
    internal const string Tag = "Agents";

    private static readonly Action<ILogger, Exception?> BackfillFailed = LoggerMessage.Define(LogLevel.Warning,
        new EventId(1, nameof(BackfillFailed)), "Default agent backfill failed");

    public string Name => "Agents";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<AgentsDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql =>
                npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema)));
        services.AddSingleton(AgentPermissions.Manifest);
        services.AddScoped<AgentScope>();
        services.AddScoped<AgentPermissionPolicies>();
        services.AddScoped<IAgentPermissionPolicies>(sp => sp.GetRequiredService<AgentPermissionPolicies>());
        services.AddScoped<IAgentVersionQuery, AgentVersionQuery>();
        services.AddScoped<IAgentDirectory>(sp => (AgentVersionQuery)sp.GetRequiredService<IAgentVersionQuery>());
        services.AddScoped<DefaultAgentProvisioner>();
        services.AddScoped<IDefaultAgents>(sp => sp.GetRequiredService<DefaultAgentProvisioner>());
        services.AddScoped<CreateAgentHandler>();
        services.AddScoped<ListAgentsHandler>();
        services.AddScoped<UpdateAgentHandler>();
        services.AddValidatorsFromAssemblyContaining<AgentInputValidator>(includeInternalTypes: true);
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(AgentsModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AgentsDbContext>().Database.MigrateAsync(cancellationToken);
        try
        {
            await scope.ServiceProvider.GetRequiredService<DefaultAgentProvisioner>().BackfillAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Never block startup; the first use of an account creates its default agent.
            BackfillFailed(scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger<AgentsModule>(), exception);
        }
    }
}
