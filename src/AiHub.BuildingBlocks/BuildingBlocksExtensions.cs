using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Iso.Access;

namespace AiHub.BuildingBlocks;

/// <summary>Names of the connection strings the application reads.</summary>
public static class ConnectionNames
{
    /// <summary>The single Postgres database; every module owns a schema inside it.</summary>
    public const string Database = "aihub";
}

/// <summary>Composition of the cross-cutting building blocks.</summary>
public static class BuildingBlocksExtensions
{
    /// <summary>Registers clock, ids, current user/tenant, problem handling, database access and idempotency.</summary>
    public static IServiceCollection AddBuildingBlocks(this IServiceCollection services, IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString(ConnectionNames.Database)
            ?? throw new InvalidOperationException($"Connection string '{ConnectionNames.Database}' is missing.");

        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IPrefixedIdGenerator, PrefixedIdGenerator>();
        services.AddHttpContextAccessor();
        services.AddScoped<ICurrentUser, CurrentUser>();
        services.AddScoped<ICurrentTenant, CurrentTenant>();
        services.AddNpgsqlDataSource(connectionString);
        services.AddSingleton<IdempotencyStore>();
        services.AddProblemHandling();
        services.AddOptions<PlatformOptions>().BindConfiguration(PlatformOptions.SectionName);
        services.AddSingleton<IPlatformAdmins, ConfiguredPlatformAdmins>();
        services.AddMemoryCache();
        services.TryAddSingleton<IPermissionCache, InMemoryPermissionCache>();
        services.AddSingleton(sp => new PermissionCatalog(sp.GetServices<ModuleAuthorizationManifest>()));
        services.AddSingleton<IOperationCatalog>(sp => sp.GetRequiredService<PermissionCatalog>());
        services.AddScoped<OperationPolicy>();
        services.AddScoped<StepUp>();
        services.AddHttpClient<IStepUpVerifier, KeycloakStepUpVerifier>(client => client.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
            .RemoveAllLoggers();
        return services;
    }

    /// <summary>Registers JWT bearer authentication against the configured Keycloak realm.</summary>
    public static IServiceCollection AddAiHubAuth(this IServiceCollection services) =>
        services.AddAiHubAuthentication();

    /// <summary>Exception handling plus problem bodies for bare status codes. Place first in the pipeline.</summary>
    public static IApplicationBuilder UseProblemResponses(this IApplicationBuilder app) => app.UseProblemHandling();

    /// <summary>Idempotency-Key handling. Place after authentication.</summary>
    public static IApplicationBuilder UseIdempotency(this IApplicationBuilder app) =>
        app.UseMiddleware<IdempotencyMiddleware>();

    /// <summary>Creates the shared <c>platform</c> schema objects.</summary>
    public static async Task InitializePlatformAsync(this IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IdempotencyStore>().EnsureSchemaAsync(cancellationToken);
    }
}
