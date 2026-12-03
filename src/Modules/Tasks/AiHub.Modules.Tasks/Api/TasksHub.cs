using System.Collections.Concurrent;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Pagination;
using AiHub.BuildingBlocks.Realtime;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Tasks.Api.Features.Timeline;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Tasks.Api;

internal sealed class TasksHub(TaskAccess access, IAuthorizer authorizer, TasksDbContext db, TaskSubscriptions subscriptions) : Hub
{
    /// <summary>Every connection joins its user's group (owner-only pushes such as <c>InboxSuggestionAdded</c>).</summary>
    public override async Task OnConnectedAsync()
    {
        try
        {
            var caller = await access.CallerAsync(Context.ConnectionAborted);
            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.User(caller.TenantId, caller.Id), Context.ConnectionAborted);
        }
        catch (ProblemException)
        {
            // No tenant could be resolved; task subscriptions still report the problem when the client asks for them.
        }

        await base.OnConnectedAsync();
    }

    public async Task SubscribeTask(string task_id, string? last_event_id = null)
    {
        var ct = Context.ConnectionAborted;
        try
        {
            var caller = await access.CallerAsync(ct);
            var resource = new ResourceRef(TaskPermissions.Resource, task_id);
            var task = await access.GetAsync(caller, task_id, ct);
            await DemandAsync(caller, resource, ct);
            var after = last_event_id is null
                ? 0
                : await TimelineEndpoints.ReadEventSequenceAsync(db, task_id, last_event_id, ct);
            while (after < task.Sequence)
            {
                var rows = await TimelineEndpoints.ReadRowsAsync(db, task_id, after, PageRequest.MaxLimit, ct);
                foreach (var row in rows.Where(row => row.Seq <= task.Sequence))
                {
                    await Clients.Caller.SendAsync(TaskRealtime.TaskEvent, task_id, row.ToView(), ct);
                    after = row.Seq;
                }
            }

            subscriptions.Add(Context.ConnectionId, new TaskSubscription(caller, resource) { Sequence = after });
        }
        catch (ProblemException exception)
        {
            throw new HubException(exception.Code);
        }
    }

    public Task UnsubscribeTask(string task_id)
    {
        subscriptions.Remove(Context.ConnectionId, new ResourceRef(TaskPermissions.Resource, task_id));
        return Task.CompletedTask;
    }

    public async Task SubscribeProject(string project_id)
    {
        var ct = Context.ConnectionAborted;
        try
        {
            var caller = await access.CallerAsync(ct);
            var resource = new ResourceRef(TaskPermissions.ProjectResource, project_id);
            await DemandAsync(caller, resource, ct);
            var sequences = await TaskAccess.OwnedBy(db, caller).Where(task => task.ProjectId == project_id)
                .ToDictionaryAsync(task => task.Id, task => task.Sequence, ct);
            subscriptions.Add(Context.ConnectionId, new TaskSubscription(caller, resource, sequences));
            await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.Project(caller.TenantId, project_id), ct);
        }
        catch (ProblemException exception)
        {
            throw new HubException(exception.Code);
        }
    }

    public async Task UnsubscribeProject(string project_id)
    {
        subscriptions.Remove(Context.ConnectionId, new ResourceRef(TaskPermissions.ProjectResource, project_id));
        try
        {
            var caller = await access.CallerAsync(Context.ConnectionAborted);
            await Groups.RemoveFromGroupAsync(Context.ConnectionId, RealtimeGroups.Project(caller.TenantId, project_id));
        }
        catch (ProblemException)
        {
            // No tenant, so no group was joined.
        }
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        subscriptions.RemoveConnection(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    private async Task DemandAsync(Subject caller, ResourceRef resource, CancellationToken ct)
    {
        if (!await authorizer.CanAsync(caller, TaskPermissions.Read, resource, ct))
        {
            throw new HubException("forbidden");
        }
    }
}

internal sealed record TaskSubscription(Subject Caller, ResourceRef Resource, Dictionary<string, long>? ProjectSequences = null)
{
    public long Sequence { get; set; }
}

internal sealed class TaskSubscriptions
{
    private readonly ConcurrentDictionary<(string Connection, ResourceRef Resource), TaskSubscription> subscriptions = new();

    public KeyValuePair<(string Connection, ResourceRef Resource), TaskSubscription>[] Snapshot() => subscriptions.ToArray();

    public void Add(string connection, TaskSubscription subscription) => subscriptions[(connection, subscription.Resource)] = subscription;

    public void Remove(string connection, ResourceRef resource) => subscriptions.TryRemove((connection, resource), out _);

    public void RemoveConnection(string connection)
    {
        foreach (var key in subscriptions.Keys.Where(key => key.Connection == connection))
        {
            subscriptions.TryRemove(key, out _);
        }
    }
}

internal sealed partial class TaskRealtime(IServiceScopeFactory scopeFactory, IHubContext<TasksHub> hub,
    TaskSubscriptions subscriptions, ILogger<TaskRealtime> logger) : BackgroundService
{
    internal const string TaskEvent = "TaskEvent";
    private const string TaskUpdated = "TaskUpdated";
    private const string ApprovalRequested = "ApprovalRequested";
    private const string ApprovalDecided = "ApprovalDecided";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(200));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            foreach (var (key, subscription) in subscriptions.Snapshot())
            {
                try
                {
                    await SendAsync(key.Connection, subscription, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception)
                {
                    LogDeliveryError(logger, exception);
                }
            }
        }
    }

    private async Task SendAsync(string connection, TaskSubscription subscription, CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var auth = scope.ServiceProvider.GetRequiredService<IAuthorizer>();
        if (!await auth.CanAsync(subscription.Caller, TaskPermissions.Read, subscription.Resource, ct))
        {
            subscriptions.Remove(connection, subscription.Resource);
            return;
        }

        var db = scope.ServiceProvider.GetRequiredService<TasksDbContext>();
        var tasks = TaskAccess.OwnedBy(db, subscription.Caller);
        var client = hub.Clients.Client(connection);
        var resourceId = subscription.Resource.Id;
        if (subscription.ProjectSequences is { } projectSequences)
        {
            var rows = await tasks.Where(task => task.ProjectId == resourceId).ToListAsync(ct);
            foreach (var row in rows)
            {
                if (row.Sequence <= projectSequences.GetValueOrDefault(row.Id)
                    || !await auth.CanAsync(subscription.Caller, TaskPermissions.Read, new ResourceRef(TaskPermissions.Resource, row.Id), ct))
                {
                    continue;
                }

                await client.SendAsync(TaskUpdated, row.ToView(), ct);
                projectSequences[row.Id] = row.Sequence;
            }

            return;
        }

        var task = await tasks.SingleOrDefaultAsync(row => row.Id == resourceId, ct);
        if (task is null || task.Sequence <= subscription.Sequence)
        {
            return;
        }

        var events = await TimelineEndpoints.ReadRowsAsync(db, task.Id, subscription.Sequence, PageRequest.MaxLimit, ct);
        var mayReadApproval = await auth.CanAsync(subscription.Caller, ApprovalPermissions.Read, subscription.Resource, ct);
        var statusChanged = false;
        foreach (var row in events)
        {
            await client.SendAsync(TaskEvent, task.Id, row.ToView(), ct);
            if (mayReadApproval && row.Approval is { } json)
            {
                var approval = JsonSerializer.Deserialize<ApprovalSnapshot>(json, TaskWire.Json)!;
                await client.SendAsync(approval.Status == ApprovalStates.Pending ? ApprovalRequested : ApprovalDecided, approval, ct);
            }

            statusChanged |= row.Kind == TaskEvents.Status;
        }

        if (statusChanged)
        {
            await client.SendAsync(TaskUpdated, task.ToView(), ct);
        }

        if (events.Count > 0)
        {
            subscription.Sequence = events[^1].Seq;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Error delivering task updates")]
    private static partial void LogDeliveryError(ILogger logger, Exception exception);
}
