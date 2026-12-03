using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using TaskStatus = AiHub.Modules.Tasks.Domain.TaskStatus;

namespace AiHub.Modules.Tasks.Application;

internal sealed class TaskActorDirectory(TasksDbContext db, IRunnerJobDispatcher dispatcher) : ITaskActorDirectory
{
    internal const string ChangesTool = "agent.changes";

    public async Task<(string UserId, bool Succeeded)?> GetCreatorAsync(string tenantId, string projectId, string taskId, CancellationToken ct)
    {
        var actor = await db.Tasks.AsNoTracking()
            .Where(task => task.TenantId == tenantId && task.ProjectId == projectId && task.Id == taskId)
            .Select(task => new { task.UserId, task.Status })
            .SingleOrDefaultAsync(ct);
        return actor is null ? null : (actor.UserId, actor.Status == TaskStatus.Succeeded);
    }

    public async Task<JsonElement> GetSubmittedChangesAsync(string tenantId, string projectId, string taskId, string userId, CancellationToken ct)
    {
        var task = await db.Tasks.AsNoTracking().SingleOrDefaultAsync(
            task => task.TenantId == tenantId && task.ProjectId == projectId && task.Id == taskId && task.UserId == userId, ct)
            ?? throw Problems.NotFound("Task not found");
        var run = task.ReadState();
        if (task.Status != TaskStatus.Succeeded || run.BaselineTree is null || run.SubmittedCommit is null
            || run.RunnerId is null || run.WorktreeId is null)
        {
            throw Problems.Conflict("task_changes_unavailable", "Submit task changes before running this action.");
        }

        var timeout = TimeSpan.FromSeconds(30);
        var request = JsonSerializer.SerializeToElement(new
        {
            worktree_id = run.WorktreeId, baseline = run.BaselineTree, commit = run.SubmittedCommit,
        }, TaskWire.Json);
        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(tenantId, run.RunnerId, ChangesTool, request,
            TaskId: taskId, Timeout: timeout, Pinned: run.VpsRunnerId is not null), ct);
        job = await dispatcher.WaitAsync(tenantId, job.Id, timeout, ct);
        if (job.Status != RunnerJobStatus.Succeeded || job.Output is not { ValueKind: JsonValueKind.Object } output
            || !output.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
        {
            throw Problems.Conflict("task_changes_unavailable", "The station could not provide a complete change set.");
        }

        return changes;
    }
}
