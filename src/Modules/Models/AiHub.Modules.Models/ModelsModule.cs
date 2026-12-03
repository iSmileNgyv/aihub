using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Features;
using AiHub.Modules.Models.Features.CreateModelAccount;
using AiHub.Modules.Models.Features.AdminAgentAccounts;
using AiHub.Modules.Models.Features.DeleteModelAccount;
using AiHub.Modules.Models.Features.ListModelAccounts;
using AiHub.Modules.Models.Features.ModelAccountLogins;
using AiHub.Modules.Models.Features.PoolStatus;
using AiHub.Modules.Models.Features.Subscriptions;
using AiHub.Modules.Models.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiHub.Modules.Models;

public sealed class ModelsModule : IModule
{
    internal const string Schema = "models";
    internal const string MigrationsHistoryTable = "__ef_migrations_history";
    internal const string Tag = "Model accounts";

    public string Name => "Models";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ModelsDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql =>
                npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema)));

        var protection = services.AddDataProtection().SetApplicationName("AiHub");
        var keyRingPath = configuration[ModelOptions.KeyRingPathKey];
        if (!string.IsNullOrWhiteSpace(keyRingPath))
        {
            protection.PersistKeysToFileSystem(new DirectoryInfo(keyRingPath));
        }

        services.AddOptions<ModelOptions>().BindConfiguration(ModelOptions.SectionName);
        services.AddSingleton(ModelPermissions.Manifest);
        services.AddSingleton<IModelEngineFactory, ModelEngineFactory>();
        services.AddSingleton<CredentialVault>();
        services.AddSingleton<LoginSessions>();
        services.AddHostedService<LoginSessionCleanup>();
        services.AddSingleton<IAgentLoginLauncher, LocalCliLoginLauncher>();
        services.AddScoped<IModelAccountAccess, ModelAccountAccess>();
        services.AddScoped<IModelAccountCatalog, ModelAccountCatalog>();
        services.AddScoped<ModelCredentialResolver>();
        services.AddScoped<IModelCredentialResolver>(sp => sp.GetRequiredService<ModelCredentialResolver>());
        services.AddScoped<DeleteModelAccountHandler>();
        services.AddScoped<PoolStatusHandler>();
        services.AddScoped<SubscriptionHandler>();
        services.AddScoped<AdminAgentAccountsHandler>();
        services.AddScoped<ModelAccountLoginsHandler>();
        services.AddScoped<CreateModelAccountHandler>();
        services.AddScoped<ListModelAccountsHandler>();
        services.AddValidatorsFromAssemblyContaining<CreateModelAccountValidator>(includeInternalTypes: true);
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(ModelsModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ModelsDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
