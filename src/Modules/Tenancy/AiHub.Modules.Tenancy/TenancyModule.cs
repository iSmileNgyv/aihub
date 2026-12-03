using Iso.Access;
using AiHub.BuildingBlocks;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tenancy.Authorization;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Features.Grants;
using AiHub.Modules.Tenancy.Features.Members;
using AiHub.Modules.Tenancy.Features.Invitations;
using AiHub.Modules.Tenancy.Features.Roles;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Features.CreateTenant;
using AiHub.Modules.Tenancy.Features.GetMe;
using AiHub.Modules.Tenancy.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy;

/// <summary>Entry point of the Tenancy module: tenants, memberships, the current user's view. The only public type besides the contracts.</summary>
public sealed class TenancyModule : IModule
{
    public string Name => "Tenancy";

    public void ConfigureServices(IServiceCollection services, IConfiguration configuration)
    {
        services.AddDbContextWithWolverineIntegration<TenancyDbContext>((sp, options) =>
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), npgsql =>
                npgsql.MigrationsHistoryTable(TenancyConstants.MigrationsHistoryTable, TenancyConstants.Schema)),
            Messaging.Schema);

        services.AddValidatorsFromAssemblyContaining<CreateTenantValidator>(includeInternalTypes: true);
        services.AddScoped<GetMeHandler>();
        services.AddScoped<CreateTenantHandler>();
        services.AddScoped<TenantMutationForInvites>();
        services.AddScoped<TenantMutation>();
        services.AddScoped<RoleStore>();
        services.AddScoped<RoleCommands>();
        services.AddScoped<MemberCommands>();
        services.AddScoped<InvitationCommands>();
        services.AddScoped<GrantCommands>();
        services.AddScoped<ResourceOwnership>();
        services.AddScoped<IResourceOwnership>(sp => sp.GetRequiredService<ResourceOwnership>());
        services.AddScoped<IResourceOwnerGrants>(sp => sp.GetRequiredService<ResourceOwnership>());
        services.AddScoped<IResourceOwners, ResourceOwners>();

        // Authorization: catalog manifest, the decision point and the lookups the building blocks need.
        services.AddSingleton(TenancyPermissions.Manifest);
        services.AddSingleton(TenancyPermissions.MembersManifest);
        services.AddScoped<AccessSnapshotProvider>();
        services.AddScoped<PermissionAuthorizer>();
        services.AddScoped<IAuthorizer>(sp => sp.GetRequiredService<PermissionAuthorizer>());
        services.AddScoped<IAccessEvaluator>(sp => sp.GetRequiredService<PermissionAuthorizer>());
        services.AddScoped<IAccessStore, OperationAccessStore>();
        services.AddScoped<IStepUpChallenges>(sp => new EfStepUpChallenges(sp.GetRequiredService<TenancyDbContext>()));
        services.AddScoped<IMembershipDirectory, MembershipDirectory>();
        services.AddScoped<IPlatformMemberDirectory, PlatformMemberDirectory>();
        services.AddScoped<IPlatformAuditLog, PlatformAuditLog>();

        services.ConfigureWolverine(options =>
        {
            options.Discovery.IncludeType<TenancyMessageHandlers.TenantCreatedConsumer>();
            options.Discovery.IncludeType<TenancyMessageHandlers.InvitationResendConsumer>();
            options.PublishMessage<InvitationResendRequested>().ToLocalQueue(TenancyConstants.EventsQueue).UseDurableInbox();
            options.PublishMessage<TenantCreated>().ToLocalQueue(TenancyConstants.EventsQueue).UseDurableInbox();
        });
    }

    public void MapEndpoints(IEndpointRouteBuilder v1) => v1.MapEndpointsFrom(typeof(TenancyModule).Assembly);

    public async Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        await db.Database.MigrateAsync(cancellationToken);
    }
}
