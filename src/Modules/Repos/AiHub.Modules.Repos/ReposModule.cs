using AiHub.BuildingBlocks.Notifications;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Repos.Features;
using AiHub.Modules.Repos.Persistence;
using AiHub.Modules.Repos.PullRequests;
using AiHub.Modules.Repos.Vcs;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace AiHub.Modules.Repos;

/// <summary>Git and ChronoVCS repositories on the stations, and pull requests (stored here, merged on the repository).</summary>
public sealed class ReposModule : IModule
{
    internal const string Schema = "repos";
    internal const string MigrationsHistoryTable = "__ef_migrations_history";

    public string Name => "Repos";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<INotificationAction, NotificationPullRequestAction>();
        services.AddDbContext<ReposDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql => npgsql.MigrationsHistoryTable(MigrationsHistoryTable, Schema)));
        services.AddOptions<ReposOptions>().BindConfiguration(ReposOptions.SectionName);
        services.AddSingleton<RepoLocks>();
        services.AddScoped<RepoDirectory>();
        services.AddScoped<StationVcs>();
        services.AddScoped<RepoOperations>();
        services.AddScoped<PullRequestService>();
        services.AddScoped<ITaskPullRequests, TaskPullRequests>();
        services.AddScoped<IRepoRefs, RepoRefsDirectory>();
        services.AddScoped<SyncService>();
        services.AddScoped<PreviewBranches>();
        services.AddScoped<TaskWorktrees>();
        services.AddScoped<TaskBranchService>();
        services.AddScoped<ITaskBranches>(sp => sp.GetRequiredService<TaskBranchService>());
        services.AddScoped<IPreviewBranchSwitch>(sp => sp.GetRequiredService<TaskBranchService>());
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(ReposModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ReposDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
