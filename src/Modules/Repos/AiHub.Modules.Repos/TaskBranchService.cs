using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Tests.Contracts;
using AiHub.Modules.Repos.Features;
using AiHub.Modules.Repos.Persistence;
using AiHub.Modules.Repos.PullRequests;
using AiHub.Modules.Repos.Vcs;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Repos;

/// <summary>Task flow on top of the repository: a branch per task, one commit when it reaches review, an automatic pull request.</summary>
internal sealed class TaskBranchService(
    RepoDirectory repos, StationVcs station, RepoOperations ops, RepoLocks locks, ReposDbContext db, PullRequestService pullRequests,
    TimeProvider clock, PreviewBranches previews, TaskWorktrees worktrees, ITaskOwnership tasks, IUiTaskChecks? uiTests = null) : ITaskBranches, IPreviewBranchSwitch
{
    private const string Prefix = "task/";

    public async Task<TaskBranchInfo> BeginAsync(string tenantId, string projectId, string taskId, CancellationToken ct)
    {
        var repo = await repos.ResolveAsync(tenantId, projectId, null, ct);
        var branch = Prefix + taskId;
        return await locks.RunAsync(repo, async () =>
        {
            var existing = await db.TaskBranches.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.ProjectId == projectId && x.TaskId == taskId, ct);
            var status = await ops.StatusAsync(repo, ct);
            if (status.Merge is { InProgress: true })
            {
                throw Problems.Conflict("merge_in_progress", "A merge is in progress", "Finish or abort it before an agent starts.");
            }

            if (status.Branch is null)
            {
                throw VcsProblems.From(repo.Engine, VcsProblems.DetachedHead, "Check out a branch before an agent starts.");
            }

            var baseBranch = existing?.BaseBranch;
            if (baseBranch is null)
            {
                baseBranch = status.Branch.StartsWith(Prefix, StringComparison.Ordinal)
                    ? await db.TaskBranches.Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Branch == status.Branch)
                        .Select(x => x.BaseBranch).SingleOrDefaultAsync(ct) ?? await pullRequests.DefaultBranchAsync(repo, ct)
                    : status.Branch;
            }
            if (existing is null)
            {
                db.TaskBranches.Add(new TaskBranchRow
                {
                    TaskId = taskId, TenantId = tenantId, ProjectId = projectId, Branch = branch, BaseBranch = baseBranch, CreatedAt = clock.GetUtcNow(),
                });
                await db.SaveChangesAsync(ct);
            }

            // Existing installations may still have the task branch checked out in the base workspace.
            if (status.Branch == branch)
                await previews.SwitchAsync(repo, status, baseBranch, ProjectPreview.OnBase(baseBranch), ct);

            var workspace = await worktrees.OpenAsync(repo, taskId, baseBranch, ct);
            return new TaskBranchInfo(branch, baseBranch, workspace.WorktreeId);
        }, ct);
    }

    public async Task<TaskSubmitResult> SubmitAsync(TaskSubmission submission, CancellationToken ct)
    {
        var repo = await repos.ResolveAsync(submission.TenantId, submission.ProjectId, null, ct);
        var info = await db.TaskBranches.SingleOrDefaultAsync(x => x.TaskId == submission.TaskId && x.TenantId == submission.TenantId && x.ProjectId == submission.ProjectId, ct)
            ?? throw Problems.NotFound("The task has no branch");
        var result = await locks.RunAsync(repo, async () =>
        {
            var baseStatus = await ops.StatusAsync(repo, ct);
            var legacy = baseStatus.Branch == info.Branch;
            var workspace = legacy ? repo : await worktrees.OpenAsync(repo, info.TaskId, info.BaseBranch, ct);
            var status = legacy ? baseStatus : await ops.StatusAsync(workspace, ct);
            if (status.Branch != info.Branch)
            {
                throw Problems.Conflict("task_branch_changed", "The worktree is no longer on the task branch");
            }

            var author = $"{submission.AgentName} <agent@aihub.local>";
            var committed = await station.CallAsync(workspace, "vcs.commit", new { message = submission.Manual ? submission.Title : "Apply AI task changes", author, task_submission = true }, ct);
            var changed = !StationVcs.Flag(committed, "nothing_to_commit");
            var commit = StationVcs.Str(committed, "commit");
            if (legacy)
            {
                await previews.SwitchAsync(repo, await ops.StatusAsync(repo, ct), info.BaseBranch, ProjectPreview.OnBase(info.BaseBranch), ct);
                await worktrees.OpenAsync(repo, info.TaskId, info.BaseBranch, ct);
            }
            else
            {
                await worktrees.ExchangeAsync(repo, info.TaskId, info.Branch, import: true, ct);
            }

            var open = info.PullRequestId is null ? null : await db.PullRequests.SingleOrDefaultAsync(x => x.Id == info.PullRequestId, ct);
            if (open is { State: PullRequestStates.Open })
            {
                open.ChangesRequested = false;
                open.Description = submission.Description ?? open.Description;
                await db.SaveChangesAsync(ct);
                await pullRequests.RefreshAsync(repo, open, ct);
                return new TaskSubmitResult(changed, open.Id, open.Number, commit);
            }

            var heads = (await ops.BranchesAsync(repo, ct)).Where(b => !b.Remote).ToDictionary(b => b.Name, b => b.Head);
            if (!changed && heads.TryGetValue(info.Branch, out var taskHead) && heads.TryGetValue(info.BaseBranch, out var baseHead) && taskHead == baseHead)
            {
                await worktrees.CloseAsync(repo, info.TaskId, info.Branch, deleteBranch: true, ct);
                return new TaskSubmitResult(false, null, null, null);
            }

            var row = await pullRequests.OpenAsync(repo, new OpenPullRequest(submission.Title, submission.Description, info.Branch, info.BaseBranch, null,
                submission.TaskId, submission.Manual ? "user" : "agent", submission.AgentId, submission.AgentName, true, submission.OwnerId), ct);
            info.PullRequestId = row.Id;
            await db.SaveChangesAsync(ct);
            return new TaskSubmitResult(true, row.Id, row.Number, commit);
        }, ct);
        if (result is { Changed: true, PullRequestId: { } requestId } && uiTests is not null && submission.OwnerId is { } owner)
        {
            await uiTests.RunBeforeReviewAsync(submission.TenantId, submission.ProjectId, submission.TaskId, owner, info.Branch, result.Commit, ct);
            await locks.RunAsync(repo, async () =>
            {
                var request = await pullRequests.GetAsync(submission.TenantId, requestId, ct);
                await pullRequests.RefreshAsync(repo, request, ct);
            }, ct);
        }
        return result;
    }

    public Task DiscardAsync(string tenantId, string projectId, string taskId, CancellationToken ct) =>
        EndAsync(tenantId, projectId, taskId, discard: true, ct);

    public Task ReleaseAsync(string tenantId, string projectId, string taskId, CancellationToken ct) =>
        EndAsync(tenantId, projectId, taskId, discard: false, ct);

    private async Task EndAsync(string tenantId, string projectId, string taskId, bool discard, CancellationToken ct)
    {
        var info = await db.TaskBranches.SingleOrDefaultAsync(x => x.TaskId == taskId && x.TenantId == tenantId && x.ProjectId == projectId, ct);
        if (info is null)
        {
            return;
        }

        var repo = await repos.ResolveAsync(tenantId, projectId, null, ct);
        await locks.RunAsync(repo, async () =>
        {
            var pr = info.PullRequestId is null ? null : await db.PullRequests.SingleOrDefaultAsync(x => x.Id == info.PullRequestId, ct);
            if (discard && pr?.State == PullRequestStates.Merged)
            {
                throw Problems.Conflict("pull_request_not_open", "The pull request is already merged");
            }

            var status = await ops.StatusAsync(repo, ct);
            var preview = await previews.GetAsync(repo, ct);
            if (status.Branch == info.Branch || preview.TaskId == taskId)
            {
                await previews.SwitchAsync(repo, status, info.BaseBranch, ProjectPreview.OnBase(info.BaseBranch), ct);
            }

            await worktrees.CloseAsync(repo, taskId, info.Branch, discard, ct, preserve: !discard);
            if (discard && pr?.State == PullRequestStates.Open)
                await pullRequests.CloseAsync(pr, ct);
        }, ct);
    }

    public async Task SwitchAsync(Subject caller, string projectId, bool followTask, CancellationToken ct)
    {
        var repo = await repos.ResolveAsync(caller.TenantId, projectId, null, ct);
        await locks.RunAsync(repo, async () =>
        {
            var state = await previews.GetAsync(repo, ct);
            if (state.TaskId is null || state.BaseRef is null)
            {
                throw Problems.Conflict("preview_task_unavailable", "There is no task to follow");
            }

            if (followTask && !await tasks.IsOwnerAsync(caller, state.TaskId, ct))
                throw Problems.NotFound("Task not found");

            if (!state.CanSwitch)
            {
                throw ProjectPreview.LegacyCheckoutInUse();
            }

            var branch = followTask ? Prefix + state.TaskId : state.BaseRef;
            await previews.SwitchAsync(repo, await ops.StatusAsync(repo, ct), branch, state.SwitchTo(branch), ct);
        }, ct);
    }
}
