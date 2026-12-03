using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure;

namespace AiHub.Modules.Tasks.Application;

/// <summary>Talks to the station job of a real task: cancel it, or restore the files it changed.</summary>
/// <summary>Restores the files a task changed (used to undo writes made in a read-only mode).</summary>
internal interface ITaskFilesReverter
{
    Task RevertAsync(TaskSaga task, CancellationToken ct);

    /// <summary>Restores only <paramref name="paths"/> to the task baseline.</summary>
    Task RevertPathsAsync(TaskSaga task, IReadOnlyList<string> paths, CancellationToken ct);
}

internal sealed class TaskJobControl(IRunnerJobDispatcher dispatcher, ITaskRunnerJobs jobs, ITaskBranches branches, IModelCredentialResolver credentials, TimeProvider clock) : ITaskFilesReverter
{
    private static readonly TimeSpan RevertTimeout = TimeSpan.FromSeconds(60);

    public async Task CancelAsync(TaskSaga task, CancellationToken ct)
    {
        if (task.ProjectId is not { } projectId)
        {
            return;
        }

        var state = task.ReadState();
        var active = (await jobs.UnfinishedIdsAsync(task.TenantId, task.Id, RealTaskExecutor.Tool, ct)).ToList();
        if (state.VpsRunnerId is not null)
        {
            foreach (var tool in VpsTools.HandOperations)
            {
                active.AddRange(await jobs.UnfinishedIdsAsync(task.TenantId, task.Id, tool, ct));
            }
        }

        foreach (var jobId in active)
        {
            try
            {
                await dispatcher.CancelAsync(task.TenantId, jobId, "Task cancelled", ct);
                var job = await dispatcher.WaitAsync(task.TenantId, jobId, TimeSpan.FromSeconds(15), ct);
                if (!job.IsFinished)
                {
                    throw Problems.Conflict("agent_still_running", "The station has not stopped the agent yet", "Retry cancellation before switching branches.");
                }
            }
            catch (ProblemException problem) when (problem.Status == 404)
            {
                // No job remains to cancel.
            }
        }

        if (state.AccountId is { } accountId && state.StepStartedAt is { } started && state.JobId is { } currentJobId
            && await dispatcher.GetAsync(task.TenantId, currentJobId, ct) is { IsFinished: true } finished)
        {
            var minutes = Math.Max(0, ((finished.FinishedAt ?? clock.GetUtcNow()) - started).TotalMinutes);
            await credentials.ReportAsync(accountId, task.TenantId, AccountOutcome.Ok, null, minutes, ct, state.PoolUsageId);
            state.StepStartedAt = null;
            task.WriteState(state);
        }

        if (state.Branch is null)
            await branches.DiscardAsync(task.TenantId, projectId, task.Id, ct);
        else
            await branches.ReleaseAsync(task.TenantId, projectId, task.Id, ct);
    }

    public Task RevertAsync(TaskSaga task, CancellationToken ct) => RevertPathsAsync(task, task.ReadState().Paths, ct);

    public async Task RevertPathsAsync(TaskSaga task, IReadOnlyList<string> paths, CancellationToken ct)
    {
        var state = task.ReadState();
        if (state.RunnerId is null || state.WorktreeId is null || state.BaselineTree is null)
        {
            throw Problems.Conflict("revert_unavailable", "Cannot reject", "The files were not tracked, so they cannot be restored.");
        }

        var input = JsonSerializer.SerializeToElement(
            new { worktree_id = state.WorktreeId, baseline_tree = state.BaselineTree, paths }, TaskWire.Json);
        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(task.TenantId, state.RunnerId, "agent.revert", input,
            TaskId: task.Id, Timeout: RevertTimeout, Pinned: state.VpsRunnerId is not null), ct);
        job = await dispatcher.WaitAsync(task.TenantId, job.Id, RevertTimeout + TimeSpan.FromSeconds(10), ct);
        if (job.Status != RunnerJobStatus.Succeeded)
        {
            throw Problems.Conflict("revert_failed", "Could not restore the files", job.Error?.Message ?? "The station did not finish in time.");
        }
    }
}
