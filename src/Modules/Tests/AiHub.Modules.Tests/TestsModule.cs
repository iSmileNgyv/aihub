using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tests.Contracts;
using AiHub.Modules.Tests.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiHub.Modules.Tests;

public sealed class TestsModule : IModule
{
    internal const string Schema = "ui_tests";
    public string Name => "Tests";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<UiTestsOptions>().BindConfiguration(UiTestsOptions.Section);
        services.AddDbContext<TestsDbContext>((sp, options) => options.UseNpgsql(
            sp.GetRequiredService<NpgsqlDataSource>(), db => db.MigrationsHistoryTable("__ef_migrations_history", Schema)));
        services.AddScoped<TestsScope>();
        services.AddScoped<ScenarioFiles>();
        services.AddScoped<BrowserJobs>();
        services.AddScoped<IBrowserPreviewTarget, BrowserPreviewTarget>();
        services.AddScoped<TestRuns>();
        services.AddScoped<BrowserEvidence>();
        services.AddScoped<AiTestTasks>();
        services.AddScoped<IUiTaskChecks, UiTaskChecks>();
        services.AddScoped<RunExecution>();
        services.AddScoped<TestsNotifications>();
        services.AddScoped<AiHub.Modules.Runners.Contracts.IRunnerJobObserver>(sp => sp.GetRequiredService<TestsNotifications>());
        services.AddHostedService<TestsWorker>();
        services.AddDataProtection();
        services.AddSignalR();
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(TestsModule).Assembly);

    public static void MapTransport(IEndpointRouteBuilder routes)
    {
        routes.MapHub<TestsHub>(RealtimeRoutes.UiTests, options => options.CloseOnAuthenticationExpiration = true)
            .RequireAuthorization();
        routes.MapPut("/runner/v1/browser-artifacts/{runId}/{key}/{slot}",
            (string runId, string key, string slot, HttpRequest request, BrowserEvidence evidence, CancellationToken ct) =>
                evidence.UploadAsync(runId, key, slot, request, ct)).AllowAnonymous();
        routes.MapGet(BrowserEvidence.TaskEvidenceRoute + "/{runId}/{artifactId}",
            (string runId, string artifactId, HttpRequest request, HttpResponse response, BrowserEvidence evidence, CancellationToken ct) =>
                evidence.ReadAttachmentAsync(runId, artifactId, request, response, ct)).AllowAnonymous();
    }

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TestsDbContext>().Database.MigrateAsync(cancellationToken);
    }
}

internal sealed class UiTestsOptions
{
    public const string Section = "UiTests";
    public string? RunnerId { get; set; }
    public string? RunnerTenant { get; set; }
    public string AgentEvidenceOrigin { get; set; } = "http://localhost:5080";
    public bool BeforeReview { get; set; }
}
