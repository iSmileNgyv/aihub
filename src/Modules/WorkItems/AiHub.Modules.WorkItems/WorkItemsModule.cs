using AiHub.BuildingBlocks;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Realtime;
using AiHub.BuildingBlocks.Http;
using AiHub.Modules.WorkItems.Realtime;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.Builder;
using AiHub.Modules.WorkItems.Contracts;
using AiHub.Modules.WorkItems.Features;
using AiHub.Modules.WorkItems.Persistence;
using AiHub.Modules.WorkItems.Features.PromptTemplates;
using FluentValidation;
using AiHub.Modules.WorkItems.Scheduling;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.WorkItems;

public sealed class WorkItemsModule : IModule
{
    internal const string Schema = "work_items";
    internal const string Migrations = "__ef_migrations";
    private const string ScheduleQueue = "work-item-schedule";

    public string Name => "WorkItems";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContextWithWolverineIntegration<WorkItemsDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npg => npg.MigrationsHistoryTable(Migrations, Schema))
                .AddInterceptors(sp.GetRequiredService<WorkItemChangeInterceptor>()),
            Messaging.Schema);
        services.AddAiHubRealtime();
        services.AddSignalR();
        services.AddSingleton<WorkItemChangeInterceptor>();
        services.AddSingleton<IRealtimeSink>(sp => new HubRealtimeSink<NotificationsHub>(RealtimeHubs.Notifications, sp.GetRequiredService<IHubContext<NotificationsHub>>()));
        services.AddSingleton<IRealtimeSink>(sp => new HubRealtimeSink<WorkItemsHub>(RealtimeHubs.WorkItems, sp.GetRequiredService<IHubContext<WorkItemsHub>>()));
        foreach (var manifest in WorkItemPermissions.Manifests)
        {
            services.AddSingleton(manifest);
        }

        services.AddScoped<WorkItemScope>();
        services.AddScoped<PromptTemplateHandler>();
        services.AddScoped<IValidator<PromptTemplateInput>, PromptTemplateValidator>();
        services.AddScoped<StatusStore>();
        services.AddScoped<WorkItemService>();
        services.AddScoped<ProgressSync>();
        services.AddScoped<IInboxSuggestions, InboxSuggestions>();
        services.AddOptions<InboxOptions>().BindConfiguration(InboxOptions.Section).Validate(value => value.MaxNewPerHour > 0 && value.DuplicateWindow >= TimeSpan.Zero).ValidateOnStart();
        services.AddOptions<WorkItemOptions>().BindConfiguration(WorkItemOptions.Section)
            .Validate(value => value.ProgressInterval > TimeSpan.Zero).ValidateOnStart();
        services.AddHostedService<ProgressSyncWorker>();
        services.ConfigureWolverine(options =>
        {
            options.Discovery.IncludeType<ScheduledStart.ScheduledStartHandler>();
            options.PublishMessage<StartScheduledWorkItem>().ToLocalQueue(ScheduleQueue).UseDurableInbox();
        });
    }

    public static void MapRealtime(IEndpointRouteBuilder routes)
    {
        routes.MapHub<NotificationsHub>(RealtimeRoutes.Notifications, options => options.CloseOnAuthenticationExpiration = true).RequireAuthorization();
        routes.MapHub<WorkItemsHub>(RealtimeRoutes.WorkItems, options => options.CloseOnAuthenticationExpiration = true).RequireAuthorization();
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(WorkItemsModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<WorkItemsDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
