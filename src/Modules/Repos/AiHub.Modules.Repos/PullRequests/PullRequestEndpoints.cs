using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Features;
using AiHub.Modules.Repos.Persistence;
using AiHub.Modules.Repos.Vcs;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Repos.PullRequests;

internal static class PullRequestRoutes
{
    public const string Project = "project_id";
    public const string Pr = "pr_id";
    public const string Collection = "/projects/{" + Project + "}/pull-requests";
    public const string Item = "/pull-requests/{" + Pr + "}";
    public const string Sync = "/projects/{" + Project + "}/sync";

    public static ValueTask<ResourceRef?> ProjectResourceAsync(EndpointFilterInvocationContext context) =>
        ValueTask.FromResult<ResourceRef?>(new ResourceRef(ProjectPermissions.Resource, (string)context.HttpContext.GetRouteValue(Project)!));

    public static async ValueTask<ResourceRef?> PrResourceAsync(EndpointFilterInvocationContext context)
    {
        var id = (string)context.HttpContext.GetRouteValue(Pr)!;
        var db = context.HttpContext.RequestServices.GetRequiredService<ReposDbContext>();
        var project = await db.PullRequests.AsNoTracking().Where(x => x.Id == id).Select(x => x.ProjectId)
            .SingleOrDefaultAsync(context.HttpContext.RequestAborted);
        return project is null ? null : new ResourceRef(ProjectPermissions.Resource, project);
    }
}

internal sealed record PullRequestInputBody(string? Title, string? Description, string? SourceBranch, string? TargetBranch, string? WorkItemId, string? TaskId);

internal sealed record MergeBody(string? Method);

internal sealed record RequestChangesBody(string? Comment);

internal sealed record SyncBody(string? Action, string? Branch);

internal sealed record ResolveBody(List<ResolutionInput>? Resolutions);

internal sealed class PullRequestEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(PullRequestRoutes.Collection, async ([FromRoute(Name = PullRequestRoutes.Project)] string projectId, string? state, string? work_item_id,
                string? cursor, int? limit, ICurrentTenant tenant, ICurrentUser user, ReposDbContext db, ITaskOwnership tasks, CancellationToken ct) =>
            {
                var tenantId = (await tenant.GetAsync(ct)).TenantId;
                var page = PageRequest.Create(cursor, limit);
                var after = page.After is not null && int.TryParse(page.After, out var number) ? number : int.MaxValue;
                var query = db.PullRequests.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Number < after);
                if (state is PullRequestStates.Open or PullRequestStates.Merged or PullRequestStates.Closed)
                {
                    query = query.Where(x => x.State == state);
                }

                if (!string.IsNullOrEmpty(work_item_id))
                {
                    query = query.Where(x => x.WorkItemId == work_item_id);
                }

                var rows = await query.OrderByDescending(x => x.Number).Take(page.FetchSize).ToListAsync(ct);
                var result = CursorPage.From(rows, page.Limit, row => row.Number.ToString(System.Globalization.CultureInfo.InvariantCulture));
                var taskIds = result.Items.Select(row => row.TaskId).OfType<string>().Distinct().ToArray();
                var owned = (await tasks.OwnedIdsAsync(Subject.ForUser(tenantId, user.UserId), taskIds, ct)).ToHashSet(StringComparer.Ordinal);
                return TypedResults.Ok(new CursorPage<PullRequestView>(result.Items
                    .Select(row => PullRequestView.From(row, row.TaskId is null || owned.Contains(row.TaskId))).ToList(), result.NextCursor));
            })
            .RequirePermission(ProjectPermissions.PullRequestsRead, PullRequestRoutes.ProjectResourceAsync).WithName("getProjectsPullRequests");

        routes.MapPost(PullRequestRoutes.Collection, async ([FromRoute(Name = PullRequestRoutes.Project)] string projectId, PullRequestInputBody body,
                ICurrentTenant tenant, ICurrentUser user, RepoDirectory repos, PullRequestService service, ITaskOwnership tasks, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.SourceBranch))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["source_branch"] = ["Choose the branch to merge."] });
                }

                var tenantId = (await tenant.GetAsync(ct)).TenantId;
                if (body.TaskId is { } taskId && !await tasks.IsOwnerAsync(Subject.ForUser(tenantId, user.UserId), taskId, ct))
                    throw Problems.NotFound("Task not found");

                var repo = await repos.ResolveAsync(tenantId, projectId, null, ct);
                var row = await service.OpenAsync(repo, new OpenPullRequest(
                    string.IsNullOrWhiteSpace(body.Title) ? body.SourceBranch : body.Title.Trim(), body.Description, body.SourceBranch, body.TargetBranch,
                    body.WorkItemId, body.TaskId, "user", user.UserId, user.Name, false), ct);
                return TypedResults.Created($"{ApiRoutes.V1}/pull-requests/{row.Id}", PullRequestView.From(row, includeTask: true));
            })
            .RequirePermission(ProjectPermissions.Update, PullRequestRoutes.ProjectResourceAsync).WithTenantIdempotency().WithName("postProjectsPullRequests");

        routes.MapGet(PullRequestRoutes.Item, async ([FromRoute(Name = PullRequestRoutes.Pr)] string id, ICurrentTenant tenant, RepoDirectory repos,
                PullRequestService service, ICurrentUser user, ITaskOwnership tasks, CancellationToken ct) =>
            {
                var tenantId = (await tenant.GetAsync(ct)).TenantId;
                var row = await service.GetAsync(tenantId, id, ct);
                if (row.State == PullRequestStates.Open)
                {
                    await service.RefreshFromApiAsync(await repos.ResolveAsync(tenantId, row.ProjectId, null, ct), row, ct);
                }

                return TypedResults.Ok(await ViewAsync(row, user, tasks, ct));
            })
            .RequirePermission(ProjectPermissions.PullRequestsRead, PullRequestRoutes.PrResourceAsync).WithName("getPullRequests");

        routes.MapPost(PullRequestRoutes.Item + "/merge", async ([FromRoute(Name = PullRequestRoutes.Pr)] string id, MergeBody body, ICurrentTenant tenant,
                RepoDirectory repos, PullRequestService service, ICurrentUser user, ITaskOwnership tasks, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Method))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["method"] = ["Choose a merge method."] });
                }

                var tenantId = (await tenant.GetAsync(ct)).TenantId;
                var row = await service.GetAsync(tenantId, id, ct);
                var repo = await repos.ResolveAsync(tenantId, row.ProjectId, null, ct);
                return TypedResults.Ok(await ViewAsync(await service.MergeAsync(repo, row, body.Method, ct, user.UserId), user, tasks, ct));
            })
            .RequirePermission(ProjectPermissions.PullRequestsMerge, PullRequestRoutes.PrResourceAsync).WithName("postPullRequestsMerge");

        routes.MapPost(PullRequestRoutes.Item + "/request-changes", async ([FromRoute(Name = PullRequestRoutes.Pr)] string id, RequestChangesBody body,
                ICurrentTenant tenant, ICurrentUser user, PullRequestService service, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Comment))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["comment"] = ["Write what should change."] });
                }

                var row = await service.GetAsync((await tenant.GetAsync(ct)).TenantId, id, ct);
                var caller = Subject.ForUser(row.TenantId, user.UserId);
                return TypedResults.Ok(PullRequestView.From(await service.RequestChangesAsync(caller, row, body.Comment.Trim(), ct), includeTask: true));
            })
            .RequirePermission(ProjectPermissions.PullRequestsMerge, PullRequestRoutes.PrResourceAsync).WithName("postPullRequestsRequestChanges");

        routes.MapPost(PullRequestRoutes.Item + "/close", async ([FromRoute(Name = PullRequestRoutes.Pr)] string id, ICurrentTenant tenant,
                RepoDirectory repos, PullRequestService service, ICurrentUser user, ITaskOwnership tasks, CancellationToken ct) =>
            {
                var row = await service.GetAsync((await tenant.GetAsync(ct)).TenantId, id, ct);
                var repo = await repos.ResolveAsync(row.TenantId, row.ProjectId, null, ct);
                return TypedResults.Ok(await ViewAsync(await service.RejectAsync(repo, row, ct), user, tasks, ct));
            })
            .RequirePermission(ProjectPermissions.PullRequestsMerge, PullRequestRoutes.PrResourceAsync).WithName("postPullRequestsClose");

        routes.MapGet(PullRequestRoutes.Sync, async ([FromRoute(Name = PullRequestRoutes.Project)] string projectId, ICurrentTenant tenant, RepoDirectory repos,
                SyncService sync, CancellationToken ct, string? branch) =>
                TypedResults.Ok(await sync.GetAsync(await repos.ResolveAsync((await tenant.GetAsync(ct)).TenantId, projectId, null, ct), ct, branch)))
            .RequirePermission(ProjectPermissions.Read, PullRequestRoutes.ProjectResourceAsync).WithName("getProjectsSync");

        routes.MapPost(PullRequestRoutes.Sync, async ([FromRoute(Name = PullRequestRoutes.Project)] string projectId, SyncBody body, ICurrentTenant tenant,
                RepoDirectory repos, SyncService sync, CancellationToken ct) =>
            {
                if (string.IsNullOrWhiteSpace(body.Action))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["action"] = ["Use fetch, pull or push."] });
                }

                var repo = await repos.ResolveAsync((await tenant.GetAsync(ct)).TenantId, projectId, null, ct);
                return TypedResults.Accepted((string?)null, await sync.RunAsync(repo, body.Action, body.Branch, ct));
            })
            .RequirePermission(ProjectPermissions.Sync, PullRequestRoutes.ProjectResourceAsync).WithTenantIdempotency().WithName("postProjectsSync");

        routes.MapPost(PullRequestRoutes.Sync + "/resolve", async ([FromRoute(Name = PullRequestRoutes.Project)] string projectId, ResolveBody body,
                ICurrentTenant tenant, RepoDirectory repos, SyncService sync, CancellationToken ct, string? branch) =>
            {
                if (body.Resolutions is not { Count: > 0 })
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["resolutions"] = ["Send at least one resolution."] });
                }

                var repo = await repos.ResolveAsync((await tenant.GetAsync(ct)).TenantId, projectId, null, ct);
                return TypedResults.Ok(await sync.ResolveAsync(repo, body.Resolutions, ct, branch));
            })
            .RequirePermission(ProjectPermissions.Sync, PullRequestRoutes.ProjectResourceAsync).WithName("postProjectsSyncResolve");

        // Not in the OpenAPI contract: abandon the merge in progress (see Repos/QUESTIONS.md).
        routes.MapPost(PullRequestRoutes.Sync + "/abort", async ([FromRoute(Name = PullRequestRoutes.Project)] string projectId, ICurrentTenant tenant,
                RepoDirectory repos, SyncService sync, CancellationToken ct, string? branch) =>
                TypedResults.Ok(await sync.AbortAsync(await repos.ResolveAsync((await tenant.GetAsync(ct)).TenantId, projectId, null, ct), ct, branch)))
            .RequirePermission(ProjectPermissions.Sync, PullRequestRoutes.ProjectResourceAsync).WithName("postProjectsSyncAbort");
    }

    private static async Task<PullRequestView> ViewAsync(PullRequestRow row, ICurrentUser user, ITaskOwnership tasks, CancellationToken ct) =>
        PullRequestView.From(row, row.TaskId is null || await tasks.IsOwnerAsync(Subject.ForUser(row.TenantId, user.UserId), row.TaskId, ct));

}
