using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// Claims runtime actions (start, restart, sleep, stop) from the database with a lease, watches starting and running projects
/// and puts idle projects to sleep. Everything lives in the database, so it survives restarts and several hosts can share it.
/// </summary>
internal sealed class RuntimeWorker(IServiceScopeFactory scopes, IOptions<ProjectOptions> options, TimeProvider clock, ILogger<RuntimeWorker> logger)
    : BackgroundService
{
    private const int StatsEvery = 5;
    private DateTimeOffset nextMonitor = DateTimeOffset.MinValue;
    private int tick;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                worked = await RunOneAsync(stoppingToken);
                if (clock.GetUtcNow() >= nextMonitor)
                {
                    nextMonitor = clock.GetUtcNow().AddSeconds(options.Value.RuntimeMonitorSeconds);
                    await MonitorAllAsync(stoppingToken);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ProjectLog.RuntimeWorkerFailed(logger, exception);
            }

            if (!worked)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), clock, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    internal async Task<bool> RunOneAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var now = clock.GetUtcNow();
        var until = now.AddSeconds(options.Value.RuntimeLeaseSeconds);
        await db.Projects.Where(x => x.PreviewRestartPending && x.RuntimeWork == null && x.ArchivedAt == null && x.Work == null)
            .ExecuteUpdateAsync(update => update
                .SetProperty(x => x.RuntimeWork, x => x.RuntimeState == RuntimeStates.Sleeping || x.RuntimeState == RuntimeStates.Stopped
                    ? null : RuntimeWorks.Restart)
                .SetProperty(x => x.RuntimeState, x => x.RuntimeState == RuntimeStates.Sleeping || x.RuntimeState == RuntimeStates.Stopped
                    ? x.RuntimeState : RuntimeStates.Starting)
                .SetProperty(x => x.PreviewRestartPending, false), ct);
        var claimed = (await db.Projects.FromSqlInterpolated($"""
            UPDATE projects.projects SET runtime_lease_until = {until}
            WHERE id = (SELECT id FROM projects.projects
                        WHERE runtime_work IS NOT NULL AND archived_at IS NULL AND work IS NULL
                              AND (runtime_lease_until IS NULL OR runtime_lease_until < {now})
                        ORDER BY created_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).ToListAsync(ct)).SingleOrDefault();
        if (claimed is null)
        {
            return false;
        }

        await scope.ServiceProvider.GetRequiredService<RuntimeRunner>().RunWorkAsync(claimed, ct);
        return true;
    }

    private async Task MonitorTasksAsync(CancellationToken ct)
    {
        await using var list = scopes.CreateAsyncScope();
        var db = list.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var items = await db.TaskPreviews.AsNoTracking()
            .Where(x => x.State == RuntimeStates.Running || x.State == RuntimeStates.Starting)
            .Select(x => new { x.TenantId, x.ProjectId, x.TaskId }).ToListAsync(ct);
        foreach (var item in items)
        {
            await using var scope = scopes.CreateAsyncScope();
            try
            {
                await scope.ServiceProvider.GetRequiredService<TaskPreviews>().MonitorAsync(item.TenantId, item.ProjectId, item.TaskId, ct);
            }
            catch (Exception exception) when (exception is StationException or AiHub.BuildingBlocks.Errors.ProblemException)
            {
                ProjectLog.MonitorFailed(logger, item.TaskId, exception.Message);
            }
        }
    }

    internal async Task MonitorAllAsync(CancellationToken ct)
    {
        tick++;
        await MonitorTasksAsync(ct);
        await using (var scope = scopes.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<RuntimeRunner>().SleepIdleAsync(ct);
        }

        List<string> ids;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            ids = await db.Projects.AsNoTracking()
                .Where(x => x.ArchivedAt == null && x.RuntimeWork == null && (x.RuntimeState == RuntimeStates.Starting || x.RuntimeState == RuntimeStates.Running))
                .Select(x => x.Id).ToListAsync(ct);
        }

        foreach (var id in ids)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
            var row = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id && x.RuntimeWork == null, ct);
            if (row is null)
            {
                continue;
            }

            try
            {
                await scope.ServiceProvider.GetRequiredService<RuntimeRunner>().MonitorAsync(row, tick % StatsEvery == 0, ct);
            }
            catch (StationException exception)
            {
                ProjectLog.MonitorFailed(logger, id, exception.Message);
            }
        }
    }
}
