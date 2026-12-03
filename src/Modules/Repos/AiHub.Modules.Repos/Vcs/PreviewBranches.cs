using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Features;

namespace AiHub.Modules.Repos.Vcs;

/// <summary>Coordinates the checked-out branch and the runtime that mounts it. Call inside the repository lock.</summary>
internal sealed class PreviewBranches(IProjectPreview runtime, RepoOperations ops, StationVcs station)
{
    public Task<ProjectPreview> GetAsync(RepoRef repo, CancellationToken ct) =>
        runtime.GetAsync(repo.TenantId, repo.ProjectId, ct);

    public Task<string?> FingerprintAsync(RepoRef repo, CancellationToken ct) =>
        runtime.DependencyFingerprintAsync(repo.TenantId, repo.ProjectId, ct);

    public async Task PublishAsync(RepoRef repo, ProjectPreview preview, string? previousDependencies, CancellationToken ct)
    {
        var restart = false;
        if (previousDependencies is not null)
        {
            try
            {
                var current = await FingerprintAsync(repo, ct);
                restart = current is not null && current != previousDependencies;
            }
            catch (ProblemException)
            {
                // The checkout already succeeded. Publish the ref and let the runtime report restart failures.
                restart = true;
            }
        }

        await runtime.SetAsync(repo.TenantId, repo.ProjectId, preview, restart, ct);
    }

    public async Task SwitchAsync(RepoRef repo, VcsStatusView status, string branch, ProjectPreview next, CancellationToken ct,
        bool create = false, string? start = null, bool clean = false)
    {
        string? dependencies = null;
        var switching = status.Branch != branch;
        if (switching || (clean && status.Dirty))
        {
            if (status.Merge is { InProgress: true })
            {
                throw Problems.Conflict("merge_in_progress", "Finish or abort the merge before switching the preview");
            }

            dependencies = await FingerprintAsync(repo, ct);
            await StashAsync(repo, status, branch, ct);
            if (switching)
            {
                await ops.CheckoutCoreAsync(repo, branch, create, start, ct);
            }
        }

        await PublishAsync(repo, next, dependencies, ct);
    }

    private async Task StashAsync(RepoRef repo, VcsStatusView status, string branch, CancellationToken ct)
    {
        if (!status.Dirty)
        {
            return;
        }

        var output = await station.CallAsync(repo, "vcs.stash", new
        {
            action = "push",
            message = $"AI Hub preview: save edits on {status.Branch ?? "detached HEAD"} before switching to {branch}",
            include_untracked = true,
        }, ct);
        if (!StationVcs.Flag(output, "stashed") || (await ops.StatusAsync(repo, ct)).Dirty)
        {
            throw VcsProblems.From(repo.Engine, VcsProblems.DirtyCheckout, "The engine could not stash all changes safely.");
        }
    }

    public async Task<ProjectPreview> EnsureIdleAsync(RepoRef repo, CancellationToken ct)
    {
        var preview = await GetAsync(repo, ct);
        if (preview.TaskId is not null && !preview.CanSwitch)
        {
            throw ProjectPreview.LegacyCheckoutInUse();
        }

        return preview;
    }
}
