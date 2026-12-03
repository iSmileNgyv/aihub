using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.PullRequests;
using AiHub.Modules.Repos.Persistence;
using AiHub.Modules.Repos.Vcs;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Repos.Features;

internal sealed record SyncStateView(
    string Status, string? Branch, int Ahead, int Behind, DateTimeOffset? LastSyncedAt, IReadOnlyList<SyncConflictView> Conflicts, string? Error);

internal sealed record ResolutionInput(string? Path, string? Strategy, string? Content);

/// <summary>
/// <c>/projects/{id}/sync</c>: fetch, pull and push, and the conflict flow. Pulling the source branch of an open pull request
/// merges the target into it (so the author resolves conflicts on their own branch and the target stays untouched).
/// </summary>
internal sealed class SyncService(StationVcs station, RepoOperations ops, RepoLocks locks, PullRequestService pullRequests, ReposDbContext db, TimeProvider clock, PreviewBranches previews, TaskWorktrees worktrees)
{
    public async Task<SyncStateView> GetAsync(RepoRef repo, CancellationToken ct, string? branch = null)
    {
        var task = await TaskPullRequestAsync(repo, branch, ct);
        var workspace = task is null ? repo : await worktrees.FindAsync(repo, task.TaskId!, ct) ?? repo;
        return StateOf(await ops.StatusAsync(workspace, ct), null, null);
    }

    public Task<SyncStateView> RunAsync(RepoRef repo, string action, string? branch, CancellationToken ct)
    {
        switch (action)
        {
            case "fetch":
                return Then(ops.FetchAsync(repo, ct), repo, ct);
            case "push":
                return Then(ops.PushAsync(repo, branch, ct), repo, ct);
            case "pull":
                return locks.RunAsync(repo, async () =>
                {
                    var task = await TaskPullRequestAsync(repo, branch, ct);
                    if (task is not null)
                    {
                        var workspace = await OpenForSyncAsync(repo, task, ct);
                        var merged = await station.CallAsync(workspace, "vcs.merge",
                            new { branch = task.TargetBranch, keep_conflicts = true, message = $"Merge {task.TargetBranch} into {task.SourceBranch}" }, ct);
                        if (StationVcs.Str(merged, "status") != "conflict")
                            await PublishResolutionAsync(repo, task, ct);
                        return StateOf(await ops.StatusAsync(workspace, ct), clock.GetUtcNow(), null);
                    }

                    await previews.EnsureIdleAsync(repo, ct);
                    var status = await ops.StatusAsync(repo, ct);
                    if (status.Merge is { InProgress: true })
                    {
                        throw Problems.Conflict("merge_in_progress", "A merge is already in progress", "Finish or abort it first.");
                    }

                    await PullAsync(repo, status, branch, ct);
                    return StateOf(await ops.StatusAsync(repo, ct), clock.GetUtcNow(), null);
                }, ct);
            default:
                throw Problems.Validation(new Dictionary<string, string[]> { ["action"] = ["Use fetch, pull or push."] });
        }
    }

    private async Task PullAsync(RepoRef repo, VcsStatusView status, string? branch, CancellationToken ct)
    {
        var open = branch is null ? null : await db.PullRequests.Where(x => x.ProjectId == repo.ProjectId && x.State == PullRequestStates.Open
            && x.SourceBranch == branch).OrderByDescending(x => x.Number).FirstOrDefaultAsync(ct);
        if (open is not null)
        {
            if (status.Branch != open.SourceBranch)
            {
                var preview = await previews.GetAsync(repo, ct);
                var next = preview.TaskId is null ? ProjectPreview.OnBase(open.SourceBranch) : preview.SwitchTo(open.SourceBranch);
                await previews.SwitchAsync(repo, status, open.SourceBranch, next, ct);
            }

            await station.CallAsync(repo, "vcs.merge",
                new { branch = open.TargetBranch, keep_conflicts = true, message = $"Merge {open.TargetBranch} into {open.SourceBranch}" }, ct);
            return;
        }

        var locals = (await ops.BranchesAsync(repo, ct)).Where(b => !b.Remote).Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        if (branch is not null && branch != status.Branch && locals.Contains(branch))
        {
            await station.CallAsync(repo, "vcs.merge", new { branch, keep_conflicts = true }, ct);
            return;
        }

        await station.PullAsync(repo, branch, rebase: false, keepConflicts: true, ct);
    }

    public Task<SyncStateView> ResolveAsync(RepoRef repo, IReadOnlyList<ResolutionInput> resolutions, CancellationToken ct, string? branch = null) =>
        locks.RunAsync(repo, async () =>
        {
            var task = await TaskPullRequestAsync(repo, branch, ct);
            var workspace = task is null ? repo : await OpenForSyncAsync(repo, task, ct);
            if (task is null)
                await previews.EnsureIdleAsync(repo, ct);
            var errors = new Dictionary<string, string[]>();
            var items = new List<object>();
            foreach (var item in resolutions)
            {
                switch (item.Strategy)
                {
                    case "ours" or "theirs" when !string.IsNullOrWhiteSpace(item.Path):
                        items.Add(new { path = item.Path, take = item.Strategy });
                        break;
                    case "manual" when !string.IsNullOrWhiteSpace(item.Path) && item.Content is not null:
                        items.Add(new { path = item.Path, take = "content", content = item.Content });
                        break;
                    case "agent":
                        errors["resolutions"] = ["Agent resolution is not available yet; choose ours, theirs or edit the file."];
                        break;
                    default:
                        errors["resolutions"] = ["Each resolution needs a path and a strategy (ours, theirs or manual with content)."];
                        break;
                }
            }

            if (errors.Count > 0)
            {
                throw Problems.Validation(errors);
            }

            var status = await ops.StatusAsync(workspace, ct);
            if (status.Merge is not { InProgress: true })
            {
                throw Problems.Conflict("no_merge_in_progress", "There is nothing to resolve");
            }

            var output = await station.CallAsync(workspace, "vcs.resolve", new { resolutions = items }, ct);
            if (VcsStatusView.Conflicts(output, "conflicts").Count == 0)
            {
                var merged = await station.CallAsync(workspace, "vcs.merge.continue", new { }, ct);
                if (task is not null)
                    await PublishResolutionAsync(repo, task, ct);
                else if (StationVcs.Str(merged, "commit") is { } commit && (await ops.StatusAsync(workspace, ct)).Branch is { } current)
                {
                    await pullRequests.MarkMergedAsync(repo, current, commit, ct);
                }
            }

            return StateOf(await ops.StatusAsync(workspace, ct), clock.GetUtcNow(), null);
        }, ct);

    public Task<SyncStateView> AbortAsync(RepoRef repo, CancellationToken ct, string? branch = null) =>
        locks.RunAsync(repo, async () =>
        {
            var task = await TaskPullRequestAsync(repo, branch, ct);
            var workspace = task is null ? repo : await OpenForSyncAsync(repo, task, ct);
            if (task is null)
                await previews.EnsureIdleAsync(repo, ct);
            await station.CallAsync(workspace, "vcs.merge.abort", new { }, ct);
            return StateOf(await ops.StatusAsync(workspace, ct), null, null);
        }, ct);

    private Task<PullRequestRow?> TaskPullRequestAsync(RepoRef repo, string? branch, CancellationToken ct) =>
        branch is null ? Task.FromResult<PullRequestRow?>(null) : db.PullRequests
            .Where(x => x.TenantId == repo.TenantId && x.ProjectId == repo.ProjectId && x.State == PullRequestStates.Open
                && x.SourceBranch == branch && x.TaskId != null && x.OpenedAutomatically)
            .OrderByDescending(x => x.Number).FirstOrDefaultAsync(ct);

    private async Task<RepoRef> OpenForSyncAsync(RepoRef repo, PullRequestRow pr, CancellationToken ct)
    {
        await pullRequests.EnsureTaskReadyAsync(pr, ct);
        if (pr.ChangesRequested)
            throw Problems.Conflict("task_changes_requested", "Wait until the task returns for review");
        var workspace = await worktrees.OpenAsync(repo, pr.TaskId!, pr.TargetBranch, ct);
        await worktrees.ExchangeAsync(repo, pr.TaskId!, pr.TargetBranch, import: false, ct);
        return workspace;
    }

    private async Task PublishResolutionAsync(RepoRef repo, PullRequestRow task, CancellationToken ct)
    {
        await worktrees.ExchangeAsync(repo, task.TaskId!, task.SourceBranch, import: true, ct);
        await pullRequests.RefreshAsync(repo, task, ct);
    }

    private async Task<SyncStateView> Then(Task work, RepoRef repo, CancellationToken ct)
    {
        await work;
        return StateOf(await ops.StatusAsync(repo, ct), clock.GetUtcNow(), null);
    }

    private static SyncStateView StateOf(VcsStatusView status, DateTimeOffset? syncedAt, string? error)
    {
        var conflicts = status.Merge?.Conflicts ?? [];
        var state = conflicts.Count > 0 || status.Merge is { InProgress: true } ? "conflicted"
            : status is { Ahead: > 0, Behind: > 0 } ? "diverged"
            : status.Ahead > 0 ? "ahead"
            : status.Behind > 0 ? "behind"
            : "in_sync";
        return new SyncStateView(state, status.Branch, status.Ahead, status.Behind, syncedAt, conflicts, error);
    }
}
