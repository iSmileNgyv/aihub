using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tests.Contracts;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Features;
using AiHub.Modules.Repos.Persistence;
using AiHub.Modules.Repos.Vcs;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Repos.PullRequests;

internal static class CheckStatuses
{
    public const string Pending = "pending";
    public const string Passed = "passed";
    public const string Failed = "failed";
}

internal sealed record CheckView(string Name, string Status, string? Url, string? Summary);

internal sealed record AssigneeView(string Type, string Id, string? Name);

internal sealed record PullRequestView(
    string Id, int Number, string ProjectId, string Engine, string Title, string Description, string SourceBranch, string TargetBranch, string State,
    AssigneeView OpenedBy, bool OpenedAutomatically, string? WorkItemId, string? TaskId, IReadOnlyList<CheckView> Checks, bool Mergeable,
    IReadOnlyList<SyncConflictView> Conflicts, IReadOnlyList<string> AllowedMergeMethods, bool ChangesRequested, string? MergedMethod,
    DateTimeOffset CreatedAt, DateTimeOffset? MergedAt)
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static PullRequestView From(PullRequestRow row, bool includeTask)
    {
        var checks = JsonSerializer.Deserialize<List<CheckView>>(row.ChecksJson, Json) ?? [];
        var conflicts = JsonSerializer.Deserialize<List<SyncConflictView>>(row.ConflictsJson, Json) ?? [];
        return new PullRequestView(row.Id, row.Number, row.ProjectId, row.Engine,
            !includeTask && row.OpenedAutomatically ? $"Pull request #{row.Number}" : row.Title,
            !includeTask && row.OpenedAutomatically ? string.Empty : row.Description, row.SourceBranch, row.TargetBranch, row.State,
            new AssigneeView(row.OpenedByType, row.OpenedById, row.OpenedByName), row.OpenedAutomatically, row.WorkItemId, includeTask ? row.TaskId : null, includeTask ? checks : checks.Where(check => check.Name == PullRequestService.ConflictsCheck).ToList(),
            row.Mergeable && conflicts.Count == 0, conflicts, VcsEngines.For(row.Engine).MergeMethods, row.ChangesRequested, row.MergedMethod,
            row.CreatedAt, row.MergedAt);
    }

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Json);
}

internal sealed record OpenPullRequest(
    string Title, string? Description, string SourceBranch, string? TargetBranch, string? WorkItemId, string? TaskId, string OpenerType, string OpenerId,
    string? OpenerName, bool Automatic, string? ActorId = null);

/// <summary>Pull requests live in the center: the branches live in the project's repository on its server.</summary>
internal sealed class PullRequestService(
    ReposDbContext db, StationVcs station, RepoOperations ops, RepoLocks locks, IPrefixedIdGenerator ids, TimeProvider clock, ITaskFollowUps tasks, PreviewBranches previews, TaskWorktrees worktrees, Wolverine.IMessageBus bus, IUiTaskChecks? uiTests = null, IPluginHooks? plugins = null)
{
    private const string IsolatedMergeTool = "vcs.merge.isolated";
    public const string ConflictsCheck = "conflicts";

    public async Task<PullRequestRow> GetAsync(string tenantId, string id, CancellationToken ct) =>
        await db.PullRequests.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct)
        ?? throw Problems.NotFound("Pull request not found");

    public async Task<string> DefaultBranchAsync(RepoRef repo, CancellationToken ct)
    {
        var branches = (await ops.BranchesAsync(repo, ct)).Where(b => !b.Remote).ToList();
        return branches.FirstOrDefault(b => b.Name == "main")?.Name ?? branches.FirstOrDefault(b => b.Name == "master")?.Name
            ?? branches.FirstOrDefault(b => b.Current && !b.Name.StartsWith("task/", StringComparison.Ordinal))?.Name
            ?? branches.FirstOrDefault()?.Name ?? "main";
    }

    public async Task<PullRequestRow> OpenAsync(RepoRef repo, OpenPullRequest input, CancellationToken ct)
    {
        var branches = (await ops.BranchesAsync(repo, ct)).Where(b => !b.Remote).Select(b => b.Name).ToHashSet(StringComparer.Ordinal);
        var target = input.TargetBranch ?? await DefaultBranchAsync(repo, ct);
        var errors = new Dictionary<string, string[]>();
        if (!branches.Contains(input.SourceBranch))
        {
            errors["source_branch"] = ["The branch does not exist."];
        }

        if (!branches.Contains(target))
        {
            errors["target_branch"] = ["The branch does not exist."];
        }

        if (input.SourceBranch == target)
        {
            errors["source_branch"] = ["Choose a branch other than the target."];
        }

        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }

        if (await db.PullRequests.AnyAsync(x => x.ProjectId == repo.ProjectId && x.State == PullRequestStates.Open
                && x.SourceBranch == input.SourceBranch && x.TargetBranch == target, ct))
        {
            throw Problems.Conflict("pull_request_exists", "A pull request is already open for these branches");
        }

        for (var attempt = 0; ; attempt++)
        {
            var number = (await db.PullRequests.Where(x => x.ProjectId == repo.ProjectId).MaxAsync(x => (int?)x.Number, ct) ?? 0) + 1;
            var row = new PullRequestRow
            {
                Id = ids.Create("pr"), TenantId = repo.TenantId, ProjectId = repo.ProjectId, Number = number, Engine = repo.Engine.Name,
                Title = input.Title, Description = input.Description ?? string.Empty, SourceBranch = input.SourceBranch, TargetBranch = target,
                OpenedByType = input.OpenerType, OpenedById = input.OpenerId, OpenedByName = input.OpenerName, OpenedAutomatically = input.Automatic,
                WorkItemId = input.WorkItemId, TaskId = input.TaskId, CreatedAt = clock.GetUtcNow(),
            };
            db.PullRequests.Add(row);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException) when (attempt < 3)
            {
                db.Entry(row).State = EntityState.Detached;
                continue;
            }

            await RefreshAsync(repo, row, ct);
            await NotifyPluginsAsync(HookEvents.PullRequestOpened, row, ct, input.ActorId ?? (row.OpenedByType == "user" ? row.OpenedById : null));
            return row;
        }
    }

    /// <summary>Tells the plugins enabled for the project about a pull request event. A plugin or audit fault never blocks the pull request.</summary>
    private async Task NotifyPluginsAsync(string hook, PullRequestRow row, CancellationToken ct, string? actorId = null)
    {
        if (plugins is null)
        {
            return;
        }

        try
        {
            var data = JsonSerializer.SerializeToElement(new
            {
                pull_request_id = row.Id, source_branch = row.SourceBranch, target_branch = row.TargetBranch, task_id = row.TaskId, commit = row.MergedCommit,
            });
            await plugins.DispatchAsync(new HookRequest(row.TenantId, row.ProjectId, hook, data, hook + ":" + row.Id, actorId), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Hooks are best effort for notifications; the platform action already happened.
        }
    }

    public Task RefreshFromApiAsync(RepoRef repo, PullRequestRow row, CancellationToken ct) =>
        locks.RunAsync(repo, async () =>
        {
            if (repo.Engine.Name == VcsEngineNames.ChronoVcs && (await previews.GetAsync(repo, ct)) is { TaskId: not null, CanSwitch: false })
            {
                return;
            }

            await db.Entry(row).ReloadAsync(ct);
            await RefreshAsync(repo, row, ct);
        }, ct);

    /// <summary>Re-evaluates conflicts with the target branch and the task's test results.</summary>
    public async Task RefreshAsync(RepoRef repo, PullRequestRow row, CancellationToken ct)
    {
        if (row.State != PullRequestStates.Open)
        {
            return;
        }

        var checks = new List<CheckView>();
        try
        {
            var output = await station.CallAsync(repo, IsolatedMergeTool, new { branch = row.SourceBranch, onto = row.TargetBranch, dry_run = true, task_submission = row.TaskId is not null }, ct);
            var conflicts = VcsStatusView.Conflicts(output, "conflicts");
            row.Mergeable = conflicts.Count == 0;
            row.ConflictsJson = PullRequestView.Serialize(conflicts);
            checks.Add(new CheckView(ConflictsCheck, conflicts.Count == 0 ? CheckStatuses.Passed : CheckStatuses.Failed, null,
                conflicts.Count == 0 ? $"No conflicts with {row.TargetBranch}" : $"{conflicts.Count} conflicting file(s) with {row.TargetBranch}"));
        }
        catch (ProblemException problem)
        {
            row.Mergeable = false;
            checks.Add(new CheckView(ConflictsCheck, CheckStatuses.Pending, null, problem.Detail ?? problem.Title));
        }

        if (row.TaskId is not null)
        {
            foreach (var check in await tasks.ChecksAsync(row.TenantId, row.TaskId, ct))
            {
                checks.Add(new CheckView(check.Name, check.Status, null, check.Summary));
            }
        }

        if (row.TaskId is not null && uiTests is not null)
        {
            foreach (var check in await uiTests.ReadAsync(row.TenantId, row.ProjectId, row.TaskId, ct))
                checks.Add(new CheckView(check.Name, check.Status,
                    $"/code/{row.ProjectId}?mode=tests&uiRun={check.RunId}", check.Summary));
        }

        row.ChecksJson = PullRequestView.Serialize(checks);
        row.CheckedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    public Task<PullRequestRow> MergeAsync(RepoRef repo, PullRequestRow row, string method, CancellationToken ct, string? actorId = null) =>
        locks.RunAsync(repo, async () =>
        {
            await db.Entry(row).ReloadAsync(ct);
            if (row.State == PullRequestStates.Merged && row.TaskId is { } mergedTask && row.OpenedAutomatically)
            {
                await worktrees.CloseAsync(repo, mergedTask, row.SourceBranch, deleteBranch: true, ct);
                return row;
            }
            await previews.EnsureIdleAsync(repo, ct);

            if (row.State != PullRequestStates.Open)
            {
                throw Problems.Conflict("pull_request_not_open", "The pull request is not open");
            }

            await EnsureTaskReadyAsync(row, ct);
            if (!repo.Engine.MergeMethods.Contains(method))
            {
                throw Problems.Validation(new Dictionary<string, string[]>
                {
                    ["method"] = [$"{repo.Engine.Name} allows: {string.Join(", ", repo.Engine.MergeMethods)}."],
                });
            }

            var status = await ops.StatusAsync(repo, ct);
            if (status.Merge is { InProgress: true } progress)
            {
                if (progress.Conflicts.Count > 0)
                {
                    throw ConflictProblem(progress.Conflicts);
                }

                throw Problems.Conflict("merge_in_progress", "Finish or abort the current merge before merging a pull request");
            }

            await RefreshAsync(repo, row, ct);
            var conflicts = JsonSerializer.Deserialize<List<SyncConflictView>>(row.ConflictsJson, PullRequestView.Json) ?? [];
            if (conflicts.Count > 0)
            {
                throw ConflictProblem(conflicts);
            }

            if (JsonSerializer.Deserialize<List<CheckView>>(row.ChecksJson, PullRequestView.Json)
                    ?.FirstOrDefault(c => c.Status == CheckStatuses.Failed) is { } failed)
            {
                throw Problems.Conflict("checks_failed", "A check failed", $"{failed.Name}: {failed.Summary}");
            }

            var dependencies = status.Branch == row.TargetBranch ? await previews.FingerprintAsync(repo, ct) : null;
            var message = row.OpenedAutomatically && row.TaskId is not null
                ? $"Merge pull request #{row.Number}"
                : $"Merge pull request #{row.Number}: {row.Title}";
            var merged = await station.CallAsync(repo, IsolatedMergeTool, new
            {
                branch = row.SourceBranch, onto = row.TargetBranch, strategy = method, message,
                task_submission = row.TaskId is not null,
            }, ct);
            if (StationVcs.Str(merged, "status") == "conflict")
            {
                throw ConflictProblem(VcsStatusView.Conflicts(merged, "conflicts"));
            }

            if (status.Branch == row.TargetBranch)
                await previews.PublishAsync(repo, ProjectPreview.OnBase(row.TargetBranch), dependencies, ct);
            row.State = PullRequestStates.Merged;
            row.MergedMethod = method;
            row.MergedCommit = StationVcs.Str(merged, "commit");
            row.MergedAt = clock.GetUtcNow();
            row.Mergeable = false;
            row.ChangesRequested = false;
            await db.SaveChangesAsync(ct);
            await bus.PublishAsync(new AiHub.Modules.Repos.Contracts.PullRequestMerged(row.TenantId, row.ProjectId, row.Id, row.TargetBranch, row.MergedCommit, actorId));
            await NotifyPluginsAsync(HookEvents.PullRequestMerged, row, ct, actorId);
            if (row.TaskId is { } taskId && row.OpenedAutomatically)
                await worktrees.CloseAsync(repo, taskId, row.SourceBranch, deleteBranch: true, ct);
            else if (row.TaskId is null)
            {
                await DeleteBranchAsync(repo, row.SourceBranch, ct);
            }
            return row;
        }, ct);

    public async Task<PullRequestRow> RequestChangesAsync(Subject caller, PullRequestRow row, string comment, CancellationToken ct)
    {
        if (row.State != PullRequestStates.Open)
        {
            throw Problems.Conflict("pull_request_not_open", "The pull request is not open");
        }

        if (row.TaskId is null || row.OpenedByType != "agent")
        {
            throw Problems.Conflict("no_agent_task", "Nobody to send the notes to", "This pull request was not opened by an agent task.");
        }

        await tasks.SendAsync(caller, row.TaskId, comment, ct);
        row.ChangesRequested = true;
        await db.SaveChangesAsync(ct);
        return row;
    }

    public Task<PullRequestRow> RejectAsync(RepoRef repo, PullRequestRow row, CancellationToken ct) =>
        locks.RunAsync(repo, async () =>
        {
            await db.Entry(row).ReloadAsync(ct);
            if (row.State != PullRequestStates.Open)
            {
                throw Problems.Conflict("pull_request_not_open", "The pull request is not open");
            }

            await EnsureTaskReadyAsync(row, ct);
            if (row.TaskId is { } taskId)
            {
                var preview = await previews.EnsureIdleAsync(repo, ct);
                var status = await ops.StatusAsync(repo, ct);
                if (preview.TaskId == taskId || status.Branch == row.SourceBranch)
                    await previews.SwitchAsync(repo, status, row.TargetBranch, ProjectPreview.OnBase(row.TargetBranch), ct);

                if (row.OpenedAutomatically)
                    await worktrees.CloseAsync(repo, taskId, row.SourceBranch, deleteBranch: true, ct);
            }

            return await CloseAsync(row, ct);
        }, ct);

    internal async Task EnsureTaskReadyAsync(PullRequestRow row, CancellationToken ct)
    {
        if (row.TaskId is { } taskId && await tasks.IsEditingAsync(row.TenantId, taskId, ct))
            throw Problems.Conflict("task_still_editing", "Wait until the task finishes editing");
    }

    public async Task<PullRequestRow> CloseAsync(PullRequestRow row, CancellationToken ct)
    {
        if (row.State != PullRequestStates.Open)
        {
            throw Problems.Conflict("pull_request_not_open", "The pull request is not open");
        }

        row.State = PullRequestStates.Closed;
        row.ClosedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return row;
    }

    /// <summary>Marks open pull requests whose source branch now sits at <paramref name="commit"/> as merged (after a manual merge).</summary>
    public async Task MarkMergedAsync(RepoRef repo, string target, string commit, CancellationToken ct, string? actorId = null)
    {
        var branches = (await ops.BranchesAsync(repo, ct)).Where(b => !b.Remote).ToDictionary(b => b.Name, b => b.Head);
        var open = await db.PullRequests.Where(x => x.ProjectId == repo.ProjectId && x.State == PullRequestStates.Open && x.TargetBranch == target).ToListAsync(ct);
        foreach (var row in open.Where(r => branches.TryGetValue(r.SourceBranch, out var head) && head == commit))
        {
            row.State = PullRequestStates.Merged;
            row.MergedMethod = MergeMethods.Merge;
            row.MergedCommit = commit;
            row.MergedAt = clock.GetUtcNow();
            await bus.PublishAsync(new AiHub.Modules.Repos.Contracts.PullRequestMerged(row.TenantId, row.ProjectId, row.Id, target, commit, actorId));
            await NotifyPluginsAsync(HookEvents.PullRequestMerged, row, ct, actorId);
            var preview = await previews.GetAsync(repo, ct);
            if (row.TaskId is not null && preview.TaskId == row.TaskId)
            {
                await previews.PublishAsync(repo, ProjectPreview.OnBase(target), null, ct);
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task DeleteBranchAsync(RepoRef repo, string branch, CancellationToken ct)
    {
        try
        {
            await station.CallAsync(repo, "vcs.branch.delete", new { branch }, ct);
        }
        catch (ProblemException)
        {
            // The branch stays; the pull request is merged either way.
        }
    }

    private static ProblemException ConflictProblem(IReadOnlyList<SyncConflictView> conflicts) =>
        new(409, "merge_conflict", "The branches conflict", string.Join(", ", conflicts.Select(c => c.Path)),
            actions: [new ProblemAction("Resolve the conflicts", "POST", "#resolve")]);
}
