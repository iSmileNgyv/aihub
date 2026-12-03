using AiHub.Modules.Projects.Contracts;
using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Repos.Vcs;

namespace AiHub.Modules.Repos.Features;

internal sealed record VcsBranchView(string Name, string Head, bool Current, bool Remote, int Ahead, int Behind);

internal sealed record VcsCommitView(string Id, string ShortId, string Message, string Author, IReadOnlyList<string> Parents, string CommittedAt, bool Deployed);

internal sealed record VcsReflogEntryView(string Id, string Action, string? From, string To, string Message, string Actor, string At, bool Undoable);

internal sealed record PullView(string Status, string? Commit, IReadOnlyList<string> Conflicts);

/// <summary>The repository operations behind the <c>/runners/{id}/vcs/repos/{id}/…</c> endpoints through the station and Projects remote operations.</summary>
internal sealed class RepoOperations(StationVcs station, RepoLocks locks, IProjectPreview previews)
{
    public const int DefaultLimit = 30;

    public async Task<VcsStatusView> StatusAsync(RepoRef repo, CancellationToken ct) =>
        VcsStatusView.From(await station.CallAsync(repo, "vcs.status", ct: ct));

    public async Task<IReadOnlyList<VcsBranchView>> BranchesAsync(RepoRef repo, CancellationToken ct)
    {
        var output = await station.CallAsync(repo, "vcs.branches", ct: ct);
        return output.GetProperty("branches").EnumerateArray().Select(item => new VcsBranchView(
            StationVcs.Str(item, "name") ?? string.Empty, StationVcs.Str(item, "head") ?? string.Empty, StationVcs.Flag(item, "current"),
            StationVcs.Flag(item, "remote"), StationVcs.Int(item, "ahead"), StationVcs.Int(item, "behind"))).ToList();
    }

    public async Task<CursorPage<VcsCommitView>> LogAsync(RepoRef repo, string? branch, string? path, string? cursor, int? limit, bool all, CancellationToken ct)
    {
        var page = PageRequest.Create(cursor, limit);
        var output = await station.CallAsync(repo, "vcs.log",
            new { branch, path, limit = page.Limit, cursor = page.After, all }, ct);
        var items = output.GetProperty("commits").EnumerateArray().Select(CommitOf).ToList();
        var next = StationVcs.Str(output, "next_cursor");
        return new CursorPage<VcsCommitView>(items, next is null ? null : CursorCodec.Encode(next));
    }

    public async Task<(VcsCommitView Commit, IReadOnlyList<FileDiffView> Files)> ShowAsync(RepoRef repo, string commit, CancellationToken ct)
    {
        var output = await station.CallAsync(repo, "vcs.show", new { commit }, ct);
        return (CommitOf(output.GetProperty("commit")), UnifiedDiffParser.Parse(StationVcs.Str(output, "patch") ?? string.Empty, StationVcs.Flag(output, "truncated")));
    }

    public Task<VcsStatusView> CheckoutAsync(RepoRef repo, string reference, bool create, CancellationToken ct) =>
        locks.RunAsync(repo, async () =>
        {
            var preview = await previews.GetAsync(repo.TenantId, repo.ProjectId, ct);
            if (preview.TaskId is not null)
            {
                throw ProjectPreview.LegacyCheckoutInUse();
            }

            var status = await CheckoutCoreAsync(repo, reference, create, null, ct);
            await previews.SetAsync(repo.TenantId, repo.ProjectId, new ProjectPreview(status.Branch ?? reference, null, null, false), false, ct);
            return status;
        }, ct);

    internal async Task<VcsStatusView> CheckoutCoreAsync(RepoRef repo, string reference, bool create, string? start, CancellationToken ct)
    {
        var output = await station.CallAsync(repo, "vcs.checkout", new { @ref = reference, create, start }, ct);
        return VcsStatusView.From(output.GetProperty("state"));
    }

    public Task<VcsCommitView> CommitAsync(RepoRef repo, string message, IReadOnlyList<string>? paths, string? author, CancellationToken ct) =>
        WithIdleWorktreeAsync(repo, async () =>
        {
            var output = await station.CallAsync(repo, "vcs.commit", new { message, paths = paths ?? [], author }, ct);
            if (StationVcs.Flag(output, "nothing_to_commit"))
            {
                throw Problems.Conflict("nothing_to_commit", "Nothing to commit", "There are no changes to record.");
            }

            var head = StationVcs.Str(output, "commit")!;
            var shown = await station.CallAsync(repo, "vcs.show", new { commit = head }, ct);
            return CommitOf(shown.GetProperty("commit"));
        }, ct);

    public Task<PullView> PullAsync(RepoRef repo, string? branch, bool rebase, CancellationToken ct) =>
        WithIdleWorktreeAsync(repo, async () =>
        {
            var output = await station.PullAsync(repo, branch, rebase && repo.Engine.CanRebasePull, keepConflicts: false, ct);
            return new PullView(StationVcs.Str(output, "status") ?? "up_to_date", StationVcs.Str(output, "commit"),
                VcsStatusView.Conflicts(output, "conflicts").Select(c => c.Path).ToList());
        }, ct);

    public Task PushAsync(RepoRef repo, string? branch, CancellationToken ct) =>
        locks.RunAsync(repo, () => station.PushAsync(repo, branch, ct), ct);

    public Task FetchAsync(RepoRef repo, CancellationToken ct) =>
        locks.RunAsync(repo, () => station.FetchAsync(repo, ct), ct);

    public async Task<CursorPage<VcsReflogEntryView>> ReflogAsync(RepoRef repo, string? cursor, int? limit, CancellationToken ct)
    {
        var page = PageRequest.Create(cursor, limit);
        var output = await station.CallAsync(repo, "vcs.reflog", new { limit = page.Limit, cursor = page.After }, ct);
        var items = output.GetProperty("entries").EnumerateArray().Select(item => new VcsReflogEntryView(
            StationVcs.Str(item, "id") ?? string.Empty, StationVcs.Str(item, "action") ?? string.Empty, StationVcs.Str(item, "from"),
            StationVcs.Str(item, "to") ?? string.Empty, StationVcs.Str(item, "message") ?? string.Empty, StationVcs.Str(item, "actor") ?? string.Empty,
            StationVcs.Str(item, "at") ?? string.Empty, StationVcs.Flag(item, "undoable"))).ToList();
        var next = StationVcs.Str(output, "next_cursor");
        return new CursorPage<VcsReflogEntryView>(items, next is null ? null : CursorCodec.Encode(next));
    }

    public Task<VcsStatusView> UndoAsync(RepoRef repo, string entryId, CancellationToken ct) =>
        WithIdleWorktreeAsync(repo, async () =>
        {
            await station.CallAsync(repo, "vcs.undo", new { entry_id = entryId }, ct);
            return await StatusAsync(repo, ct);
        }, ct);

    public Task<string?> RollbackAsync(RepoRef repo, string commit, string mode, CancellationToken ct) =>
        WithIdleWorktreeAsync(repo, async () =>
        {
            var output = await station.CallAsync(repo, "vcs.rollback", new { commit, mode }, ct);
            return StationVcs.Str(output, "commit");
        }, ct);

    public Task<bool> StashAsync(RepoRef repo, string action, string? message, CancellationToken ct) =>
        WithIdleWorktreeAsync(repo, async () =>
        {
            var output = await station.CallAsync(repo, "vcs.stash", new { action, message, include_untracked = true }, ct);
            return action != "push" || StationVcs.Flag(output, "stashed");
        }, ct);

    public Task UnlockAsync(RepoRef repo, CancellationToken ct) =>
        WithIdleWorktreeAsync(repo, () => station.CallAsync(repo, "vcs.unlock", ct: ct), ct);

    public Task DiscardAsync(RepoRef repo, IReadOnlyList<string>? paths, CancellationToken ct) =>
        WithIdleWorktreeAsync(repo, () => station.CallAsync(repo, "vcs.discard", new { paths = paths ?? [] }, ct), ct);

    public async Task<IReadOnlyList<string>> TagsAsync(RepoRef repo, CancellationToken ct)
    {
        if (repo.Engine.Name == VcsEngineNames.ChronoVcs)
        {
            return await station.ReleasesAsync(repo, ct);
        }

        var output = await station.CallAsync(repo, "vcs.tag", ct: ct);
        return output.GetProperty("tags").EnumerateArray().Select(tag => tag.GetString() ?? string.Empty).ToList();
    }

    public Task TagAsync(RepoRef repo, string name, string? reference, string? message, bool delete, CancellationToken ct) =>
        locks.RunAsync(repo, async () =>
        {
            if (repo.Engine.Name == VcsEngineNames.ChronoVcs)
            {
                await station.CreateReleaseAsync(repo, name, reference, message, delete, ct);
                return;
            }
            await station.CallAsync(repo, "vcs.tag", new { name, @ref = reference, message, delete }, ct);
        }, ct);

    private Task<T> WithIdleWorktreeAsync<T>(RepoRef repo, Func<Task<T>> action, CancellationToken ct) =>
        locks.RunAsync(repo, async () =>
        {
            var preview = await previews.GetAsync(repo.TenantId, repo.ProjectId, ct);
            if (preview.TaskId is not null && !preview.CanSwitch)
            {
                throw ProjectPreview.LegacyCheckoutInUse();
            }

            return await action();
        }, ct);

    private static VcsCommitView CommitOf(JsonElement item) => new(
        StationVcs.Str(item, "id") ?? string.Empty, StationVcs.Str(item, "short_id") ?? string.Empty, StationVcs.Str(item, "message") ?? string.Empty,
        StationVcs.Str(item, "author") ?? string.Empty,
        item.TryGetProperty("parents", out var parents) ? parents.EnumerateArray().Select(p => p.GetString() ?? string.Empty).ToList() : [],
        StationVcs.Str(item, "committed_at") ?? string.Empty, false);
}

/// <summary>Branches and tags for other modules (the deploy source picker).</summary>
internal sealed class RepoRefsDirectory(RepoDirectory directory, RepoOperations ops) : AiHub.Modules.Repos.Contracts.IRepoRefs
{
    public async Task<AiHub.Modules.Repos.Contracts.RepoRefs> ListAsync(string tenantId, string projectId, CancellationToken cancellationToken)
    {
        var repo = await directory.ResolveAsync(tenantId, projectId, null, cancellationToken);
        var branches = (await ops.BranchesAsync(repo, cancellationToken)).Where(x => !x.Remote)
            .Select(x => new AiHub.Modules.Repos.Contracts.RepoBranch(x.Name, x.Head)).ToList();
        return new AiHub.Modules.Repos.Contracts.RepoRefs(branches, await ops.TagsAsync(repo, cancellationToken));
    }
}
