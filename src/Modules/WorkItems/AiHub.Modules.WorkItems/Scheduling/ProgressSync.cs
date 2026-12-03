using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.WorkItems.Domain;
using AiHub.Modules.WorkItems.Features;
using AiHub.Modules.WorkItems.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.WorkItems.Scheduling;

internal sealed class WorkItemOptions
{
    public const string Section = "WorkItems";

    /// <summary>How often the status of items linked to agent tasks is reconciled with the tasks and their pull requests.</summary>
    public TimeSpan ProgressInterval { get; set; } = TimeSpan.FromSeconds(3);
}

/// <summary>
/// Carries task progress back to work items: task running -> status in category started, pull request opened -> "Review",
/// pull request merged -> done. Polls, because Tasks and Repos publish no integration events yet.
/// </summary>
internal sealed class ProgressSync(WorkItemsDbContext db, StatusStore statuses, ITaskLauncher tasks, ITaskPullRequests pullRequests,
    WorkItemService service, IPluginHooks? plugins = null)
{
    private const int BatchSize = 200;
    private static readonly string[] ActiveTaskStatuses = ["queued", "running", "waiting_approval", "waiting_input"];

    public async Task<int> SyncAsync(CancellationToken ct)
    {
        var open = await (from item in db.WorkItems
                          join status in db.Statuses on item.StatusId equals status.Id
                          where item.TaskId != null && status.Category != StatusCategories.Done && status.Category != StatusCategories.Canceled
                          orderby item.UpdatedAt descending
                          select item).Take(BatchSize).ToListAsync(ct);
        var changed = 0;
        var hooks = new List<HookRequest>();
        foreach (var tenant in open.GroupBy(x => x.TenantId))
        {
            var book = await statuses.LoadAsync(tenant.Key, ct);
            var items = tenant.ToList();
            if (items.Count == 0)
            {
                continue;
            }

            var taskIds = items.Select(x => x.TaskId!).Distinct().ToList();
            var progress = (await tasks.ProgressAsync(tenant.Key, taskIds, ct)).ToDictionary(x => x.TaskId);
            var requests = (await pullRequests.ForTasksAsync(tenant.Key, taskIds, ct)).ToDictionary(x => x.TaskId);
            foreach (var item in items)
            {
                requests.TryGetValue(item.TaskId!, out var request);
                var status = book.For(item);
                var active = progress.TryGetValue(item.TaskId!, out var task) && ActiveTaskStatuses.Contains(task.Status);
                if (request is not null && item.PullRequestId != request.PullRequestId)
                {
                    item.PullRequestId = request.PullRequestId;
                    changed++;
                }

                if (StatusRules.FollowKey(status.Category, status.Key, active, request?.State) is { } key)
                {
                    service.MoveTo(item, book.ByKey(key));
                    if (key is StatusKeys.InProgress or StatusKeys.Done)
                    {
                        var started = key == StatusKeys.InProgress;
                        var name = started ? HookEvents.TaskStarted : HookEvents.TaskFinished;
                        hooks.Add(new HookRequest(item.TenantId, item.ProjectId, name,
                            System.Text.Json.JsonSerializer.SerializeToElement(new { task_id = item.TaskId, work_item_id = item.Id, status = started ? "started" : "finished" }),
                            $"{name}:{item.TaskId}", task?.UserId));
                    }

                    service.Record(item, item.TaskId!, "status_followed_task", new { to = key, task = item.TaskId, pull_request = request?.State },
                        Assignees.Agent);
                    changed++;
                }
            }
        }

        if (changed > 0)
        {
            await db.SaveChangesAsync(ct);
        }

        foreach (var hook in plugins is null ? [] : hooks)
        {
            await plugins!.DispatchAsync(hook, ct);
        }

        return changed;
    }
}

internal sealed partial class ProgressSyncWorker(IServiceScopeFactory scopes, Microsoft.Extensions.Options.IOptions<WorkItemOptions> options,
    ILogger<ProgressSyncWorker> logger) : BackgroundService
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Work item progress sync failed")]
    private static partial void LogSyncFailed(ILogger logger, Exception exception);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.ProgressInterval);
        while (await WaitAsync(timer, stoppingToken))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<ProgressSync>().SyncAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                LogSyncFailed(logger, exception);
            }
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
