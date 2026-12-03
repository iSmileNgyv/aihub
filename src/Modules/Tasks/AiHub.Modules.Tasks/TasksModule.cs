using AiHub.BuildingBlocks.Notifications;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiHub.BuildingBlocks;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Realtime;
using Microsoft.AspNetCore.SignalR;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Tasks.Api;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Infrastructure;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.ErrorHandling;

namespace AiHub.Modules.Tasks;

public sealed class TasksModule : IModule
{
    internal const string Schema = "tasks";
    internal const string Migrations = "__ef_migrations";
    private const string Queue = "task-lifecycle";

    public string Name => "Tasks";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<INotificationAction, NotificationTaskAction>();
        services.AddDbContextWithWolverineIntegration<TasksDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npg => npg.MigrationsHistoryTable(Migrations, Schema)),
            Messaging.Schema);
        services.AddSingleton(TaskPermissions.Manifest);
        services.AddScoped<TaskAccess>();
        services.AddScoped<ITaskOwnership>(sp => sp.GetRequiredService<TaskAccess>());
        services.AddScoped<ITaskActorDirectory, TaskActorDirectory>();
        services.AddScoped<AiHub.Modules.Resources.Contracts.IResourceTaskAccess, ResourceTaskAccess>();
        services.AddScoped<TaskResourceRun>();
        services.AddScoped<TaskCommands>();
        services.AddScoped<ProjectTaskAdmission>();
        services.AddScoped<TaskStep>();
        services.AddScoped<TaskJournal>();
        services.AddValidatorsFromAssemblyContaining<TasksModule>(includeInternalTypes: true);
        services.AddOptions<TaskExecutionOptions>().BindConfiguration(TaskExecutionOptions.Section)
            .Validate(value => value.StepDelay > TimeSpan.Zero).ValidateOnStart();
        var useFakeExecutor = configuration.GetValue<bool>(TaskExecutionOptions.Section + ":UseFakeExecutor");
        services.AddScoped<TaskJobControl>();
        services.AddScoped<TaskPluginHooks>();
        services.AddScoped<ITaskFilesReverter>(sp => sp.GetRequiredService<TaskJobControl>());
        services.AddScoped<ITaskFollowUps, TaskFollowUps>();
        services.AddScoped<ITaskLauncher, TaskLauncher>();
        if (useFakeExecutor)
        {
            services.AddScoped<ITaskExecutor, FakeTaskExecutor>();
        }
        else
        {
            services.AddScoped<ITaskExecutor, RealTaskExecutor>();
        }

        services.ConfigureWolverine(options =>
        {
            options.Durability.ScheduledJobPollingTime = TimeSpan.FromMilliseconds(200);

            options.Discovery.IncludeType<TaskSaga>();
            options.Discovery.IncludeType<TaskResourceOutcomeHandlers.Handler>();
            options.PublishMessage<TaskResourceOutcome>().ToLocalQueue(Queue).UseDurableInbox();
            options.PublishMessage<BeginTask>().ToLocalQueue(Queue).UseDurableInbox();
            options.PublishMessage<ExecuteTaskStep>().ToLocalQueue(Queue).UseDurableInbox();
            options.PublishMessage<TaskApprovalDecided>().ToLocalQueue(Queue).UseDurableInbox();
            options.Policies.OnException<SagaConcurrencyException>().RetryTimes(3);
            options.Policies.OnException<DbUpdateException>(exception => exception.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: TasksDbContext.EventsPrimaryKey }).RetryTimes(3);
        });

        services.AddSignalR().AddJsonProtocol(options =>
        {
            options.PayloadSerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
            options.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        });
        services.AddAiHubRealtime();
        services.AddSingleton<IRealtimeSink>(sp => new HubRealtimeSink<TasksHub>(RealtimeHubs.Tasks, sp.GetRequiredService<IHubContext<TasksHub>>()));
        services.AddSingleton<TaskSubscriptions>();
        services.AddHostedService<TaskRealtime>();
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(TasksModule).Assembly);

    public static void MapRealtime(IEndpointRouteBuilder routes) =>
        routes.MapHub<TasksHub>(RealtimeRoutes.Tasks, options => options.CloseOnAuthenticationExpiration = true)
            .RequireAuthorization();

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<TasksDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
