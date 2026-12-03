using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Repos.Vcs;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Repos.Features;

internal static class RepoRoutes
{
    public const string Runner = "runner_id";
    public const string Repo = "repo_id";
    public const string Repos = "/runners/{" + Runner + "}/vcs/repos";
    public const string Item = Repos + "/{" + Repo + "}";
}

internal sealed record VcsRepoView(string Id, string Path, string Provider, string? RemoteUrl, string? Branch, string Head, bool Dirty, int Ahead, int Behind);

internal sealed record CommitRequest(string? Message, List<string>? Paths);

internal sealed record CheckoutRequest(string? Ref, bool Create);

internal sealed record PullRequestBody(string? Branch);

internal sealed record RollbackRequest(string? Commit, string? Mode);

internal sealed record UndoRequest(string? EntryId);

internal sealed record StashRequest(string? Action, string? Message);

internal sealed record DiscardRequest(List<string>? Paths);

internal sealed record TagRequest(string? Name, string? Ref, string? Message);

internal sealed class RepoEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(RepoRoutes.Repos, async ([FromRoute(Name = RepoRoutes.Runner)] string runnerId, ICurrentTenant tenant, IProjectDirectory projects,
                RepoDirectory repos, RepoOperations ops, CancellationToken ct) =>
            {
                var tenantId = (await tenant.GetAsync(ct)).TenantId;
                var result = new List<VcsRepoView>();
                foreach (var project in await projects.ListByRunnerAsync(tenantId, runnerId, ct))
                {
                    var repo = await repos.ResolveAsync(tenantId, project.Id, runnerId, ct);
                    try
                    {
                        var status = await ops.StatusAsync(repo, ct);
                        result.Add(new VcsRepoView(project.Id, project.WorktreeId, repo.Engine.Name == VcsEngineNames.ChronoVcs ? "chronovcs" : "git", null,
                            status.Branch, status.Head, status.Dirty, status.Ahead, status.Behind));
                    }
                    catch (ProblemException)
                    {
                        // A repository the station cannot read right now is left out of the list.
                    }
                }

                return TypedResults.Ok(result);
            })
            .RequirePermission(RunnerPermissions.VcsRead).WithName("getRunnersVcsRepos");

        routes.MapGet(RepoRoutes.Item + "/branches", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, RepoOperations ops, CancellationToken ct) =>
                TypedResults.Ok(await ops.BranchesAsync(await Resolve(http, runnerId, repoId, ct), ct)))
            .RequirePermission(RunnerPermissions.VcsRead).WithName("getRunnersVcsBranches");

        routes.MapGet(RepoRoutes.Item + "/commits", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, RepoOperations ops, string? cursor, int? limit, string? branch, string? path, bool? all,
                CancellationToken ct) =>
                TypedResults.Ok(await ops.LogAsync(await Resolve(http, runnerId, repoId, ct), branch, path, cursor, limit, all ?? branch is null, ct)))
            .RequirePermission(RunnerPermissions.VcsRead).WithName("getRunnersVcsCommits");

        routes.MapPost(RepoRoutes.Item + "/commits", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, CommitRequest body, RepoOperations ops, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Message))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["message"] = ["Write a commit message."] });
                }

                var commit = await ops.CommitAsync(await Resolve(http, runnerId, repoId, ct), body.Message, body.Paths, null, ct);
                return TypedResults.Created($"{ApiRoutes.V1}{RepoRoutes.Item.Replace("{" + RepoRoutes.Runner + "}", runnerId).Replace("{" + RepoRoutes.Repo + "}", repoId)}/commits/{commit.Id}", commit);
            })
            .RequirePermission(RunnerPermissions.VcsWrite).WithTenantIdempotency().WithName("postRunnersVcsCommits");

        routes.MapGet(RepoRoutes.Item + "/commits/{commit}", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, string commit, RepoOperations ops, CancellationToken ct) =>
            {
                var (found, files) = await ops.ShowAsync(await Resolve(http, runnerId, repoId, ct), commit, ct);
                return TypedResults.Ok(new { Commit = found, Files = files });
            })
            .RequirePermission(RunnerPermissions.VcsRead).WithName("getRunnersVcsCommitsByRef");

        routes.MapGet(RepoRoutes.Item + "/status", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, RepoOperations ops, CancellationToken ct) =>
                TypedResults.Ok(await ops.StatusAsync(await Resolve(http, runnerId, repoId, ct), ct)))
            .RequirePermission(RunnerPermissions.VcsRead).WithName("getRunnersVcsStatus");

        routes.MapPost(RepoRoutes.Item + "/pull", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, PullRequestBody? body, bool? rebase, RepoOperations ops, CancellationToken ct) =>
                TypedResults.Ok(await ops.PullAsync(await Resolve(http, runnerId, repoId, ct), body?.Branch, rebase ?? false, ct)))
            .RequirePermission(RunnerPermissions.VcsWrite).WithName("postRunnersVcsPull");

        routes.MapPost(RepoRoutes.Item + "/checkout", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, CheckoutRequest body, RepoOperations ops, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Ref))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["ref"] = ["Choose a branch or commit."] });
                }

                return TypedResults.Ok(await ops.CheckoutAsync(await Resolve(http, runnerId, repoId, ct), body.Ref, body.Create, ct));
            })
            .RequirePermission(RunnerPermissions.VcsWrite).WithName("postRunnersVcsCheckout");

        routes.MapPost(RepoRoutes.Item + "/rollback", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, RollbackRequest body, RepoOperations ops, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Commit) || body.Mode is not (null or "revert" or "reset"))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["commit"] = ["Choose a commit; mode is revert or reset."] });
                }

                var head = await ops.RollbackAsync(await Resolve(http, runnerId, repoId, ct), body.Commit, body.Mode ?? "revert", ct);
                return TypedResults.Ok(new { Commit = head });
            })
            .RequirePermission(RunnerPermissions.VcsRollback).WithName("postRunnersVcsRollback");

        routes.MapGet(RepoRoutes.Item + "/reflog", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, RepoOperations ops, string? cursor, int? limit, CancellationToken ct) =>
                TypedResults.Ok(await ops.ReflogAsync(await Resolve(http, runnerId, repoId, ct), cursor, limit, ct)))
            .RequirePermission(RunnerPermissions.VcsRead).WithName("getRunnersVcsReflog");

        routes.MapPost(RepoRoutes.Item + "/undo", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, UndoRequest body, RepoOperations ops, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.EntryId))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["entry_id"] = ["Choose a history entry."] });
                }

                return TypedResults.Ok(await ops.UndoAsync(await Resolve(http, runnerId, repoId, ct), body.EntryId, ct));
            })
            .RequirePermission(RunnerPermissions.VcsRollback).WithName("postRunnersVcsUndo");

        // Not in the OpenAPI contract: the fixes the problem banners offer (see Repos/QUESTIONS.md).
        routes.MapPost(RepoRoutes.Item + "/stash", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, StashRequest? body, RepoOperations ops, CancellationToken ct) =>
            {
                var action = body?.Action ?? "push";
                if (action is not ("push" or "pop"))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["action"] = ["Use push or pop."] });
                }

                var repo = await Resolve(http, runnerId, repoId, ct);
                var changed = await ops.StashAsync(repo, action, body?.Message, ct);
                return TypedResults.Ok(new { Changed = changed, Status = await ops.StatusAsync(repo, ct) });
            })
            .RequirePermission(RunnerPermissions.VcsWrite).WithName("postRunnersVcsStash");

        routes.MapPost(RepoRoutes.Item + "/unlock", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, RepoOperations ops, CancellationToken ct) =>
            {
                var repo = await Resolve(http, runnerId, repoId, ct);
                await ops.UnlockAsync(repo, ct);
                return TypedResults.Ok(await ops.StatusAsync(repo, ct));
            })
            .RequirePermission(RunnerPermissions.VcsWrite).WithName("postRunnersVcsUnlock");

        routes.MapPost(RepoRoutes.Item + "/discard", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, DiscardRequest? body, RepoOperations ops, CancellationToken ct) =>
            {
                var repo = await Resolve(http, runnerId, repoId, ct);
                await ops.DiscardAsync(repo, body?.Paths, ct);
                return TypedResults.Ok(await ops.StatusAsync(repo, ct));
            })
            .RequirePermission(RunnerPermissions.VcsRollback).WithName("postRunnersVcsDiscard");

        routes.MapGet(RepoRoutes.Item + "/tags", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, RepoOperations ops, CancellationToken ct) =>
                TypedResults.Ok(await ops.TagsAsync(await Resolve(http, runnerId, repoId, ct), ct)))
            .RequirePermission(RunnerPermissions.VcsRead).WithName("getRunnersVcsTags");

        routes.MapPost(RepoRoutes.Item + "/tags", async (HttpContext http, [FromRoute(Name = RepoRoutes.Runner)] string runnerId,
                [FromRoute(Name = RepoRoutes.Repo)] string repoId, TagRequest body, RepoOperations ops, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Name))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["name"] = ["Name the tag or release."] });
                }

                await ops.TagAsync(await Resolve(http, runnerId, repoId, ct), body.Name, body.Ref, body.Message, false, ct);
                return TypedResults.Created((string?)null, new { Name = body.Name });
            })
            .RequirePermission(RunnerPermissions.VcsWrite).WithName("postRunnersVcsTags");
    }

    private static async Task<RepoRef> Resolve(HttpContext http, string runnerId, string repoId, CancellationToken ct)
    {
        var tenant = await http.RequestServices.GetRequiredService<ICurrentTenant>().GetAsync(ct);
        return await http.RequestServices.GetRequiredService<RepoDirectory>().ResolveAsync(tenant.TenantId, repoId, runnerId, ct);
    }
}
