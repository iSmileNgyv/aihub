using AiHub.BuildingBlocks.Notifications;
using AiHub.BuildingBlocks;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Approvals.Features;
using AiHub.Modules.Approvals.Features.DecideApproval;
using AiHub.Modules.Approvals.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.Approvals;

public sealed class ApprovalsModule : IModule
{
    internal const string Schema = "approvals";
    internal const string Migrations = "__ef_migrations";
    private const string Queue = "task-approvals";

    public string Name => "Approvals";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<INotificationAction, NotificationApprovalAction>();
        services.AddDbContextWithWolverineIntegration<ApprovalsDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npg => npg.MigrationsHistoryTable(Migrations, Schema)),
            Messaging.Schema);
        services.AddSingleton(ApprovalPermissions.Manifest);
        services.AddScoped<DecideApprovalCommand>();
        services.AddValidatorsFromAssemblyContaining<DecisionValidator>(includeInternalTypes: true);
        services.ConfigureWolverine(options =>
        {
            options.Discovery.IncludeType<ApprovalMessageHandlers.ApprovalRequests>();
            options.PublishMessage<RequestTaskApproval>().ToLocalQueue(Queue).UseDurableInbox().Sequential();
            options.PublishMessage<ExpireTaskApproval>().ToLocalQueue(Queue).UseDurableInbox().Sequential();
        });
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(ApprovalsModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ApprovalsDbContext>().Database.MigrateAsync(cancellationToken);
    }
}
