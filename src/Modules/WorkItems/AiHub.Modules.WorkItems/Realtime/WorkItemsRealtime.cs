using System.Runtime.CompilerServices;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Realtime;
using AiHub.Modules.WorkItems.Contracts;
using AiHub.Modules.WorkItems.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace AiHub.Modules.WorkItems.Realtime;

/// <summary>Event names of <c>/hubs/notifications</c> and <c>/hubs/work-items</c>.</summary>
internal static class WorkItemEvents
{
    public const string Notification = "Notification";
    public const string InboxSuggestionAdded = "InboxSuggestionAdded";
    public const string WorkItemChanged = "WorkItemChanged";
    public const string InboxEvent = "inbox.suggestion";
}

/// <summary>A pushed notification (<c>contracts/realtime/SIGNALR.md</c>); not persisted, the Home screen reads open suggestions over REST.</summary>
internal sealed record NotificationPush(string Id, string Event, string Title, string Body, string? Href, string? TaskId, DateTimeOffset CreatedAt);

internal sealed record WorkItemChangePush(string WorkItemId, string Change, DateTimeOffset At);

/// <summary><c>/hubs/notifications</c>: every connected user joins their own group automatically.</summary>
internal sealed class NotificationsHub(ICurrentTenant tenant, ICurrentUser user) : Hub
{
    public override async Task OnConnectedAsync()
    {
        try
        {
            var tenantId = (await tenant.GetAsync(Context.ConnectionAborted)).TenantId;
            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.User(tenantId, user.UserId), Context.ConnectionAborted);
        }
        catch (ProblemException exception)
        {
            throw new HubException(exception.Code);
        }

        await base.OnConnectedAsync();
    }

    /// <summary>Notifications are not stored on the server, so there is nothing to mark; the client keeps its own read state.</summary>
#pragma warning disable CA1822 // SignalR invokes instance methods only.
    public Task MarkRead(string[] notification_ids) => Task.CompletedTask;
#pragma warning restore CA1822
}

/// <summary><c>/hubs/work-items</c>: the tenant's members get ids of changed work items and refetch over REST (which enforces access).</summary>
internal sealed class WorkItemsHub(ICurrentTenant tenant, ICurrentUser user, IAuthorizer authorizer) : Hub
{
    public override async Task OnConnectedAsync()
    {
        try
        {
            var tenantId = (await tenant.GetAsync(Context.ConnectionAborted)).TenantId;
            if (!await authorizer.CanAsync(Subject.ForUser(tenantId, user.UserId), WorkItemPermissions.Read, null, Context.ConnectionAborted))
            {
                throw new HubException("forbidden");
            }

            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.Tenant(tenantId), Context.ConnectionAborted);
        }
        catch (ProblemException exception)
        {
            throw new HubException(exception.Code);
        }

        await base.OnConnectedAsync();
    }
}

/// <summary>Announces committed work item changes to <c>/hubs/work-items</c> (ids only), whoever made them: users, auto-start or progress sync.</summary>
internal sealed class WorkItemChangeInterceptor(IRealtimePublisher publisher, TimeProvider clock) : SaveChangesInterceptor
{
    private readonly ConditionalWeakTable<DbContext, List<(string Tenant, string Id, string Change)>> pending = [];

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context)
        {
            var changes = context.ChangeTracker.Entries<WorkItemRow>()
                .Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(x => (x.Entity.TenantId, x.Entity.Id, x.State switch { EntityState.Added => "created", EntityState.Deleted => "deleted", _ => "updated" }))
                .ToList();
            pending.AddOrUpdate(context, changes);
        }

        return ValueTask.FromResult(result);
    }

    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context && pending.TryGetValue(context, out var changes))
        {
            pending.Remove(context);
            foreach (var (tenantId, id, change) in changes)
            {
                await publisher.PublishAsync(RealtimeHubs.WorkItems, RealtimeGroups.Tenant(tenantId), WorkItemEvents.WorkItemChanged,
                    CancellationToken.None, new WorkItemChangePush(id, change, clock.GetUtcNow()));
            }
        }

        return result;
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is { } context)
        {
            pending.Remove(context);
        }

        return Task.CompletedTask;
    }
}
