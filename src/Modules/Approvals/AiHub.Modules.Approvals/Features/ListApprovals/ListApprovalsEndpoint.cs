using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Approvals.Persistence;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Approvals.Features.ListApprovals;

internal sealed class ListApprovalsEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet("/approvals", ListAsync).RequireAuthenticatedOnly().WithName("getApprovals");

    private static async Task<IResult> ListAsync(string? cursor, int? limit, string? task_id, ICurrentTenant tenant, ICurrentUser user,
        IAuthorizer auth, ITaskOwnership tasks, ApprovalsDbContext db, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var caller = Subject.ForUser(tenantId, user.UserId);
        if (task_id is not null && !await tasks.IsOwnerAsync(caller, task_id, ct))
            throw Problems.NotFound("Task not found");

        var visible = await auth.VisibleIdsAsync(caller, ApprovalPermissions.Read,
            ApprovalPermissions.Resource, ct);
        if (!visible.All && (task_id is null ? visible.Ids.Count == 0 : !visible.Ids.Contains(task_id)))
        {
            throw Problems.Forbidden("Forbidden", "You cannot read approvals.");
        }

        var page = PageRequest.Create(cursor, limit);
        var after = page.After ?? string.Empty;
        var query = db.Approvals.AsNoTracking().Where(row => row.TenantId == tenantId
            && row.Status == ApprovalStates.Pending && string.Compare(row.Id, after) > 0);
        if (task_id is not null)
            query = query.Where(row => row.TaskId == task_id);
        else
        {
            var candidates = visible.All
                ? await query.Select(row => row.TaskId).Distinct().ToArrayAsync(ct)
                : visible.Ids.ToArray();
            var owned = await tasks.OwnedIdsAsync(caller, candidates, ct);
            query = query.Where(row => owned.Contains(row.TaskId));
        }

        var rows = await query.OrderBy(row => row.Id).Take(page.FetchSize).ToListAsync(ct);
        return TypedResults.Ok(CursorPage.From(rows.Select(row => row.ToSnapshot()).ToList(), page.Limit, row => row.Id));
    }
}
