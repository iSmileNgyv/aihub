using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tasks.Application;

/// <summary>Lets other modules start agent tasks through the same path as <c>POST /tasks</c>.</summary>
internal sealed class TaskLauncher(TaskCommands commands, IAuthorizer authorizer, TasksDbContext db) : ITaskLauncher
{
    public async Task<LaunchedTask> LaunchAsync(Subject caller, TaskLaunch launch, CancellationToken cancellationToken)
    {
        if (!await authorizer.CanAsync(caller, TaskPermissions.Create, null, cancellationToken))
        {
            throw Problems.Forbidden("Forbidden", "You cannot create tasks.");
        }

        if (launch.TaskId is { } stableId &&
            await db.Tasks.AsNoTracking().SingleOrDefaultAsync(row => row.Id == stableId &&
                row.TenantId == caller.TenantId && row.UserId == caller.Id, cancellationToken) is { } existing)
            return new(existing.Id, existing.AgentId, existing.ProjectId, Wire(existing.Status), existing.CreatedAt);

        var engine = launch.Engine is { } e ? new TaskEngine(e.Kind, e.Provider, e.Model, e.Effort, e.AccountId) : null;
        var budget = launch.Budget is { } b ? new TaskBudget(b.MaxCost, b.MaxTurns, b.MaxMinutes) : null;
        var view = await commands.CreateAsync(caller, new CreateTaskRequest(launch.AgentId, launch.Input, launch.ProjectId, engine, budget, null, Mode: launch.Mode, ResourceIds: launch.ResourceIds),
            cancellationToken, launch.TaskId);
        return new LaunchedTask(view.Id, view.AgentId, view.ProjectId, Wire(view.Status), view.CreatedAt);
    }

    public async Task<TaskOutcome?> OutcomeAsync(Subject caller, string taskId, CancellationToken cancellationToken)
    {
        var task = await TaskAccess.OwnedBy(db, caller).SingleOrDefaultAsync(x => x.Id == taskId, cancellationToken);
        return task is null ? null : new TaskOutcome(task.Id, task.ProjectId, Wire(task.Status), task.Summary, task.ToView().Cost);
    }

    public async Task<IReadOnlyList<TaskProgress>> ProgressAsync(string tenantId, IReadOnlyCollection<string> taskIds,
        CancellationToken cancellationToken)
    {
        var ids = taskIds.ToArray();
        var rows = await db.Tasks.AsNoTracking().Where(x => x.TenantId == tenantId && ids.Contains(x.Id))
            .Select(x => new { x.Id, x.Status, x.UserId }).ToListAsync(cancellationToken);
        return rows.Select(x => new TaskProgress(x.Id, Wire(x.Status), x.UserId)).ToList();
    }

    private static string Wire(Domain.TaskStatus status) =>
        System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(status.ToString());
}
