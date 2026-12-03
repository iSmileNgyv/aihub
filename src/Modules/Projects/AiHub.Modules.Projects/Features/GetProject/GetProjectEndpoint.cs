using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Features.GetProject;

internal sealed class GetProjectEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(ProjectRoutes.Item, async ([FromRoute(Name = ProjectRoutes.Id)] string id, GetProjectHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(id, ct)))
            .RequirePermission(ProjectPermissions.Read, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsById").WithTags(ProjectsModule.Tag);
}

internal sealed class GetProjectHandler(ProjectsDbContext db, ProjectScope scope, ProjectProgress progress, IPreviewUrlProvider previews)
{
    public async Task<ProjectView> GetAsync(string id, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var row = await scope.GetAsync(caller, id, ct);
        var detection = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == id, ct);
        return ProjectView.From(row, detection, await progress.LastLineAsync(row, ct), previews, await scope.CanSeePreviewTaskAsync(caller, row, ct));
    }
}
