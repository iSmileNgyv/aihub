using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Features;
using AiHub.Modules.Runners.Features.CreateEnrollment;
using AiHub.Modules.Runners.Features.EnrollRunner;
using AiHub.Modules.Runners.Features.GetRunner;
using AiHub.Modules.Runners.Features.ListRunners;
using AiHub.Modules.Runners.Features.Vps;
using AiHub.Modules.Runners.Features.RevokeRunner;
using AiHub.Modules.Runners.Features.RunnerMetrics;
using AiHub.Modules.Runners.Features.RunnerProjects;
using AiHub.Modules.Runners.Features.ServerMetrics;
using AiHub.Modules.Runners.Features.DispatchJob;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AiHub.Modules.Runners;

public sealed class RunnersModule : IModule
{
    internal const string Schema = "runners";
    internal const string MigrationsHistoryTable = "__ef_migrations_history";
    internal const string Tag = "Runners";

    public string Name => "Runners";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<RunnersDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql =>
                npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema)));
        services.AddOptions<RunnerOptions>().BindConfiguration(RunnerOptions.SectionName);
        services.AddSingleton(RunnerPermissions.Manifest);

        services.AddSingleton<RunnerConnections>();
        services.AddSingleton<HubKeys>();
        services.AddSingleton<JobSecrets>();
        services.AddSingleton<RunnerNotifier>();
        services.AddSingleton<RunnerGateway>();
        services.AddScoped<JobAssigner>();
        services.AddScoped<RunnerMessageProcessor>();
        services.AddScoped<RunnerJobDispatcher>();
        services.AddScoped<IRunnerJobDispatcher>(sp => sp.GetRequiredService<RunnerJobDispatcher>());
        services.AddScoped<ITaskRunnerJobs>(sp => sp.GetRequiredService<RunnerJobDispatcher>());
        services.AddScoped<RunnerAccess>();
        services.AddScoped<IRunnerDirectory, RunnerDirectory>();
        services.AddOptions<Features.Vps.VpsOptions>().BindConfiguration("Vps");
        services.AddScoped<Features.Vps.VpsHandler>();
        services.AddScoped<IManagedVpsTools, Features.Vps.ManagedVpsTools>();
        services.AddSignalR();

        services.AddScoped<CreateEnrollmentHandler>();
        services.AddScoped<EnrollRunnerHandler>();
        services.AddScoped<ListRunnersHandler>();
        services.AddScoped<GetRunnerHandler>();
        services.AddScoped<RevokeRunnerHandler>();
        services.AddScoped<RunnerMetricsHandler>();
        services.AddScoped<RunnerProjectsHandler>();
        services.AddScoped<ServerMetricsHandler>();
        services.AddScoped<DispatchJobHandler>();
        services.AddScoped<Features.ServerInspection.ServerInspection>();
        services.AddValidatorsFromAssemblyContaining<CreateEnrollmentValidator>(includeInternalTypes: true);

        // The WebSocket gateway lives in the API role; other roles must not touch job leases.
        var roles = configuration["AiHub:Roles"];
        if (string.IsNullOrWhiteSpace(roles) || roles.Contains("Api", StringComparison.OrdinalIgnoreCase))
        {
            services.AddHostedService<RunnerSupervisor>();
        }
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(RunnersModule).Assembly);

    /// <summary>Maps what lives outside <c>/api/v1</c>: runner enrollment, the runner WebSocket and the <c>/hubs/runners</c> hub.</summary>
    public static void MapGateway(IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapPost(RunnerRoutes.Enroll,
                async (EnrollRunnerInput input, EnrollRunnerHandler handler, CancellationToken ct) =>
                    TypedResults.Ok(await handler.EnrollAsync(input, ct)))
            .AllowAnonymous()
            .WithName("postRunnerEnroll").WithTags(Tag);
        app.MapGet(RunnerRoutes.Gateway, async (HttpContext http, RunnerGateway gateway) =>
            {
                if (!http.WebSockets.IsWebSocketRequest)
                {
                    return Results.StatusCode(StatusCodes.Status426UpgradeRequired);
                }

                using var socket = await http.WebSockets.AcceptWebSocketAsync();
                await gateway.RunAsync(socket, http.RequestAborted);
                return Results.Empty;
            })
            .AllowAnonymous()
            .WithName("getRunnerGateway").WithTags(Tag);
        app.MapHub<RunnersHub>(AiHub.BuildingBlocks.Http.RealtimeRoutes.Runners, options => options.CloseOnAuthenticationExpiration = true)
            .RequireAuthorization();
    }

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
        await db.Database.MigrateAsync(cancellationToken);
        var platformIds = scope.ServiceProvider.GetRequiredService<IOptions<VpsOptions>>().Value.PlatformRunnerIds;
        await RunnerScope.AssignPlatformOwnershipAsync(db, platformIds, cancellationToken);
    }
}
