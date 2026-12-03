using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Repos.Vcs;

/// <summary>Manages station worktrees while the caller holds the repository lock.</summary>
internal sealed class TaskWorktrees(StationVcs station, ITaskPreviewLifecycle previews, IPluginWorkspacePaths? plugins = null)
{
    public async Task<RepoRef?> FindAsync(RepoRef repo, string taskId, CancellationToken ct) =>
        await previews.WorkspaceAsync(repo.TenantId, repo.ProjectId, taskId, ct) is { } id ? repo with { WorktreeId = id } : null;

    public async Task<RepoRef> OpenAsync(RepoRef repo, string taskId, string baseBranch, CancellationToken ct)
    {
        var trackedPaths = plugins is null ? [] : await plugins.GetTrackedPathsAsync(repo.TenantId, repo.ProjectId, ct);
        var output = await station.CallAsync(repo, "vcs.worktree.add", new { task_id = taskId, start = baseBranch, tracked_paths = trackedPaths }, ct);
        if (trackedPaths.Count > 0 && !StationVcs.Flag(output, "tracked_paths_supported"))
            throw Problems.Conflict("tracking_unavailable", "The station does not support tracked workspace paths");

        var worktree = StationVcs.Str(output, "worktree_id")!;
        await previews.RegisterAsync(repo.TenantId, repo.ProjectId, taskId, worktree, ct);
        return repo with { WorktreeId = worktree };
    }

    public async Task CloseAsync(RepoRef repo, string taskId, string branch, bool deleteBranch, CancellationToken ct, bool preserve = false)
    {
        await previews.RemoveAsync(repo.TenantId, repo.ProjectId, taskId, ct);
        await station.CallAsync(repo, "vcs.worktree.remove", new { task_id = taskId, preserve, drop_draft = deleteBranch }, ct);
        if (deleteBranch)
        {
            var branches = await station.CallAsync(repo, "vcs.branches", ct: ct);
            if (branches.GetProperty("branches").EnumerateArray().Any(item =>
                !StationVcs.Flag(item, "remote") && StationVcs.Str(item, "name") == branch))
            {
                await station.CallAsync(repo, "vcs.branch.delete", new { branch }, ct);
            }
        }
    }

    public async Task ExchangeAsync(RepoRef repo, string taskId, string reference, bool import, CancellationToken ct)
    {
        if (repo.Engine.Name == VcsEngineNames.ChronoVcs)
            await station.CallAsync(repo, "vcs.worktree.exchange", new { task_id = taskId, @ref = reference, import }, ct);
    }
}
