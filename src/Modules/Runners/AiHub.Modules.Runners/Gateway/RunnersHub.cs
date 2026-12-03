using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Features;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.SignalR;

namespace AiHub.Modules.Runners.Gateway;

/// <summary>UI realtime channel (<c>/hubs/runners</c>): status changes and metric points of subscribed runners.</summary>
internal sealed class RunnersHub(
    ICurrentTenant tenant, ICurrentUser user, IAuthorizer authorizer, RunnerAccess access, RunnerConnections connections) : Hub
{
    public const string StatusChanged = "RunnerStatusChanged";
    public const string MetricsUpdated = "MetricsUpdated";

    public static string StatusGroup(string runnerId) => $"runner-status:{runnerId}";

    public static string PlatformStatusGroup(string runnerId) => $"platform-station-status:{runnerId}";

    public static string MetricsGroup(string runnerId) => $"runner-metrics:{runnerId}";

    public async Task SubscribeRunner(string runner_id)
    {
        var ct = Context.ConnectionAborted;
        try
        {
            var tenantId = (await tenant.GetAsync(ct)).TenantId;
            var subject = Subject.ForUser(tenantId, user.UserId);
            if (!await authorizer.CanAsync(subject, RunnerPermissions.Read, null, ct))
            {
                throw Problems.Forbidden("Forbidden", $"Missing permission '{RunnerPermissions.Read}'.");
            }

            var row = await access.GetAsync(tenantId, runner_id, ct, user.IsPlatformAdmin);
            var restricted = row.IsPlatformStation() && !user.IsPlatformAdmin;
            await Groups.AddToGroupAsync(Context.ConnectionId, restricted ? PlatformStatusGroup(runner_id) : StatusGroup(runner_id), ct);
            if (!restricted && await authorizer.CanAsync(subject, RunnerPermissions.Metrics, null, ct))
            {
                await Groups.AddToGroupAsync(Context.ConnectionId, MetricsGroup(runner_id), ct);
            }

            await Clients.Caller.SendAsync(StatusChanged, RunnerView.ForCaller(row, connections.IsOnline(row.Id), user.IsPlatformAdmin), ct);
        }
        catch (ProblemException exception)
        {
            throw new HubException(exception.Code);
        }
    }

    public async Task UnsubscribeRunner(string runner_id)
    {
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, StatusGroup(runner_id));
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, MetricsGroup(runner_id));
        await Groups.RemoveFromGroupAsync(Context.ConnectionId, PlatformStatusGroup(runner_id));
    }
}

/// <summary>Pushes runner changes to subscribed UI clients.</summary>
internal sealed class RunnerNotifier(IHubContext<RunnersHub> hub)
{
    public async Task StatusChangedAsync(RunnerRow row, bool online, CancellationToken ct)
    {
        await hub.Clients.Group(RunnersHub.StatusGroup(row.Id)).SendAsync(
            RunnersHub.StatusChanged, RunnerView.ForCaller(row, online, platformAdmin: true), ct);
        if (row.IsPlatformStation())
        {
            await hub.Clients.Group(RunnersHub.PlatformStatusGroup(row.Id)).SendAsync(
                RunnersHub.StatusChanged, RunnerView.ForCaller(row, online, platformAdmin: false), ct);
        }
    }

    public Task MetricsAsync(string runnerId, MetricPointView point, CancellationToken ct) =>
        hub.Clients.Group(RunnersHub.MetricsGroup(runnerId)).SendAsync(RunnersHub.MetricsUpdated, runnerId, point, ct);
}
