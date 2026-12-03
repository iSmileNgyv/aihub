using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Realtime;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Containers;
using AiHub.Modules.Projects.EnvVars;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Features.CreateProject;
using AiHub.Modules.Projects.Features.Detection;
using AiHub.Modules.Projects.Features.GetProject;
using AiHub.Modules.Projects.Features.ListProjects;
using AiHub.Modules.Projects.Features.ArchiveProject;
using AiHub.Modules.Projects.Features.Runtime;
using AiHub.Modules.Projects.Features.RepositoryAccess;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Projects.Runtime;
using Microsoft.Extensions.Options;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiHub.Modules.Projects;

public sealed class ProjectsModule : IModule
{
    internal const string Schema = "projects";
    internal const string MigrationsHistoryTable = "__ef_migrations_history";
    internal const string Tag = "Projects";

    public string Name => "Projects";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContext<ProjectsDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql =>
                npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema)));
        services.AddOptions<ProjectOptions>().BindConfiguration(ProjectOptions.SectionName);
        services.AddOptions<PreviewOptions>().BindConfiguration(PreviewOptions.SectionName);
        services.AddSingleton<IPreviewUrlProvider>(sp => PreviewUrls.Create(sp.GetRequiredService<IOptions<PreviewOptions>>().Value));
        services.AddSingleton(ProjectPermissions.Manifest);
        services.AddSingleton<PreviewTokens>();
        services.AddHttpClient(PreviewGateway.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = System.Net.DecompressionMethods.None,
            ConnectTimeout = TimeSpan.FromSeconds(5), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        }).ConfigureHttpClient(client => client.Timeout = TimeSpan.FromMinutes(2));

        services.AddSingleton<EnvVault>();
        services.AddScoped<EnvHandler>();
        services.AddScoped<RemoteServerSettings>();
        services.AddScoped<IProjectRemoteServers>(sp => sp.GetRequiredService<RemoteServerSettings>());
        services.AddScoped<EnvResolver>();
        services.AddScoped<IProjectEnvironment>(sp => sp.GetRequiredService<EnvResolver>());
        services.AddScoped<ProjectScope>();
        services.AddScoped<ProjectProgress>();
        services.AddScoped<StationClient>();
        services.AddSingleton<RuntimeTransfers>();
        services.AddScoped<RuntimePlacement>();
        services.AddScoped<ProjectArtifacts>();
        services.AddScoped<ProjectJobRunner>();
        services.AddSingleton<RepositoryCredentialVault>();
        services.AddScoped<IGitCredentialSource, GitCredentialSource>();
        services.AddScoped<RepositoryAccessService>();
        services.AddScoped<IProjectRepositoryRemote, ProjectRepositoryRemote>();
        services.AddScoped<IProjectDirectory, ProjectDirectory>();
        services.AddScoped<IProjectPreviewAddress, ProjectPreviewAddress>();
        services.AddScoped<IProjectDeployInfo, ProjectDeployDirectory>();
        services.AddScoped<CreateProjectHandler>();
        services.AddScoped<ListProjectsHandler>();
        services.AddScoped<GetProjectHandler>();
        services.AddScoped<ArchiveProjectHandler>();
        services.AddScoped<PatchRuntimeHandler>();
        services.AddScoped<DetectionHandler>();
        services.AddScoped<AiSetupHandler>();
        services.AddValidatorsFromAssemblyContaining<CreateProjectValidator>(includeInternalTypes: true);
        services.AddScoped<RuntimeActionHandler>();
        services.AddScoped<PreviewProblems>();
        services.AddScoped<RuntimeRunner>();
        services.AddScoped<TaskPreviews>();
        services.AddScoped<ManagedTaskPreviews>();
        services.AddScoped<ITaskPreviewLifecycle>(sp => sp.GetRequiredService<TaskPreviews>());
        services.AddScoped<IProjectPreview, ProjectPreviewRuntime>();
        services.AddScoped<RuntimeLogsHandler>();
        services.AddScoped<ProjectContainers>();
        services.AddScoped<PreviewPorts>();
        services.AddScoped<ProjectPorts>();
        services.AddHostedService<ProjectWorker>();
        services.AddHostedService<RuntimeWorker>();
        services.AddAiHubRealtime();
        services.AddHostedService<RuntimeChangePublisher>();
    }

    /// <summary>Serves <c>&lt;project&gt;.preview.&lt;domain&gt;</c> hosts (the preview gateway for projects on a VPS); other requests pass through.</summary>
    public static IApplicationBuilder UsePreviewGateway(IApplicationBuilder app) => PreviewGateway.Use(app);

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(ProjectsModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ProjectsDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
