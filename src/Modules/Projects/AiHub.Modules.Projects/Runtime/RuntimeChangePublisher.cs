using AiHub.BuildingBlocks.Realtime;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// Pushes <c>ProjectRuntimeChanged</c> (<c>/hubs/tasks</c>, project group) whenever a project's runtime row changes, whoever changed it
/// (API call, runtime worker, preview following a task). It compares a signature of the visible runtime fields, so it needs no hooks
/// in the many places that write them. The first pass only learns the current state.
/// </summary>
internal sealed class RuntimeChangePublisher(IServiceScopeFactory scopes, IRealtimePublisher realtime, ILogger<RuntimeChangePublisher> logger) : BackgroundService
{
    internal static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);
    private readonly Dictionary<string, string> seen = [];
    private bool primed;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await PublishChangesAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ProjectLog.RuntimePublishFailed(logger, exception);
            }
        }
    }

    internal async Task<int> PublishChangesAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var previews = scope.ServiceProvider.GetRequiredService<IPreviewUrlProvider>();
        var rows = await db.Projects.AsNoTracking().Where(x => x.ArchivedAt == null).ToListAsync(ct);
        var sent = 0;
        foreach (var row in rows)
        {
            var signature = string.Join('|', row.RuntimeState, row.RuntimeWork, row.Port, row.RamLimitMb, row.SleepAfter, row.PreviewRef, row.PreviewTaskId,
                row.RuntimeDetailJson);
            if (seen.TryGetValue(row.Id, out var old) && old == signature)
            {
                continue;
            }

            seen[row.Id] = signature;
            if (primed)
            {
                await realtime.PublishAsync(RealtimeHubs.Tasks, RealtimeGroups.Project(row.TenantId, row.Id), "ProjectRuntimeChanged", ct,
                    ProjectView.RuntimeOf(row, previews));
                sent++;
            }
        }

        primed = true;
        return sent;
    }
}
