using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Realtime;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tests.Persistence;
using AiHub.Modules.WorkItems.Contracts;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tests;

internal sealed class TestsHub(TestsScope scope, IAuthorizer authorizer) : Hub
{
    public async Task SubscribeProject(string project_id)
    {
        var ct = Context.ConnectionAborted;
        var caller = await scope.CallerAsync(ct);
        if (!await authorizer.CanAsync(caller, ProjectPermissions.Read, new ResourceRef(ProjectPermissions.Resource, project_id), ct))
            throw new HubException("forbidden");
        await Groups.AddToGroupAsync(Context.ConnectionId, RealtimeGroups.Project(caller.TenantId, project_id), ct);
        await Groups.AddToGroupAsync(Context.ConnectionId, PrivateProjectGroup(caller.TenantId, project_id, caller.Id), ct);
    }

    internal static string PrivateProjectGroup(string tenant, string project, string user) =>
        $"{RealtimeGroups.Project(tenant, project)}:user:{user}";
}

internal sealed class TestsNotifications(IHubContext<TestsHub> hub, TestsDbContext db, IInboxSuggestions inbox) : IRunnerJobObserver
{
    public Task PublishAsync(string tenant, string project, string run, string? owner, CancellationToken ct) =>
        hub.Clients.Group(owner is null ? RealtimeGroups.Project(tenant, project) : TestsHub.PrivateProjectGroup(tenant, project, owner)).SendAsync("UiTestRunUpdated", project, run, ct);

    public Task<InboxReportResult> FailureAsync(RunRow run, string? error, CancellationToken ct) =>
        inbox.ReportAsync(new(new(run.TenantId, run.OwnerId, InboxSources.UiTest, run.Name, error, run.ProjectId, run.TaskId,
            [$"/code/{run.ProjectId}?mode=tests&uiRun={run.Id}"]), InboxFingerprint.Create(run.ProjectId, run.Scenario, error)), ct);

    public async Task OnEventAsync(RunnerJob job, RunnerJobEvent jobEvent, CancellationToken cancellationToken)
    {
        if (job.Tool != BrowserJobs.Run || !job.Input.TryGetProperty("run_id", out var id)) return;
        var run = await db.Runs.AsNoTracking().Where(row => row.Id == id.GetString() && row.JobId == job.Id && row.RunnerTenant == job.TenantId)
            .Select(row => new { row.TenantId, row.ProjectId, row.Id, row.TaskId, row.OwnerId }).SingleOrDefaultAsync(cancellationToken);
        if (run is not null) await PublishAsync(run.TenantId, run.ProjectId, run.Id, run.TaskId is null ? null : run.OwnerId, cancellationToken);
    }
}
