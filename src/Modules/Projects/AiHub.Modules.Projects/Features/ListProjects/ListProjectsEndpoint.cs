using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Features.ListProjects;

internal sealed class ListProjectsEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(ProjectRoutes.Collection, async (string? cursor, int? limit, ListProjectsHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ListAsync(PageRequest.Create(cursor, limit), ct)))
            .RequirePermission(ProjectPermissions.List)
            .WithName("getProjects").WithTags(ProjectsModule.Tag);
}

internal sealed class ListProjectsHandler(ProjectsDbContext db, ProjectScope scope, IAuthorizer authorizer, ProjectProgress progress,
    IPreviewUrlProvider previews)
{
    public async Task<CursorPage<ProjectView>> ListAsync(PageRequest page, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var visible = await authorizer.VisibleIdsAsync(caller, ProjectPermissions.Read, ProjectPermissions.Resource, ct);
        var query = db.Projects.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.ArchivedAt == null);
        if (!visible.All)
        {
            var ids = visible.Ids.ToArray();
            query = query.Where(x => ids.Contains(x.Id));
        }

        if (page.After is { } after)
        {
            query = query.Where(x => string.Compare(x.Id, after) > 0);
        }

        var rows = await query.OrderBy(x => x.Id).Take(page.FetchSize).ToListAsync(ct);
        var keys = rows.Select(x => x.Id).ToArray();
        var detections = await db.Detections.AsNoTracking().Where(x => keys.Contains(x.ProjectId)).ToDictionaryAsync(x => x.ProjectId, ct);
        var views = new List<ProjectView>();
        foreach (var row in rows)
        {
            views.Add(ProjectView.From(row, detections.GetValueOrDefault(row.Id), await progress.LastLineAsync(row, ct), previews, await scope.CanSeePreviewTaskAsync(caller, row, ct)));
        }

        return CursorPage.From(views, page.Limit, x => x.Id);
    }
}
