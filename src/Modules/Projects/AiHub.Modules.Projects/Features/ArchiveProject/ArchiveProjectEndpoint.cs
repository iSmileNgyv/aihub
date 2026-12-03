using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Projects.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Features.ArchiveProject;

/// <summary>Archives a project: hides it, frees its port and stops pending work. The code on the server is left untouched.</summary>
internal sealed class ArchiveProjectEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapDelete(ProjectRoutes.Item, async ([FromRoute(Name = ProjectRoutes.Id)] string id, ArchiveProjectHandler handler, CancellationToken ct) =>
            {
                await handler.ArchiveAsync(id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(ProjectPermissions.Archive, ProjectRoutes.ResourceAsync)
            .WithName("deleteProjects").WithTags(ProjectsModule.Tag);
}

internal sealed class ArchiveProjectHandler(ProjectsDbContext db, ProjectScope scope, TimeProvider clock, RuntimeRunner runtime, RuntimePlacement placement, IPluginProjectLifecycle? plugins = null)
{
    public async Task ArchiveAsync(string id, CancellationToken ct)
    {
        await using var transaction = await TaskPreviews.LockAsync(db, id, ct);
        var row = await scope.GetAsync(id, ct);
        if (await db.TaskPreviews.AnyAsync(x => x.ProjectId == id, ct))
            throw Problems.Conflict("task_workspaces_active", "Close the project's task workspaces before archiving it");

        if (row.PreviewTaskId is not null)
        {
            throw ProjectPreview.LegacyCheckoutInUse();
        }

        if (row.RuntimeState != RuntimeStates.Stopped)
        {
            try
            {
                var target = await placement.ResolveAsync(row, ct);
                await runtime.StopAsync(row, target, ProjectRuntimeNames.ComposeProject(row.Id), RuntimeDetail.Parse(row.RuntimeDetailJson), remove: true, ct);
            }
            catch (StationException) when (row.VpsId is null)
            {
                // Existing standalone stations can be offline when archived.
            }
        }
        row.ArchivedAt = clock.GetUtcNow();
        row.Work = null;
        row.LeaseUntil = null;
        row.RuntimeWork = null;
        row.SleepDueAt = null;
        row.RuntimeState = RuntimeStates.Stopped;
        await db.PortAllocations.Where(x => x.ProjectId == id).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (plugins is not null)
        {
            await plugins.ProjectRemovedAsync(row.TenantId, id, ct);
        }

    }
}
