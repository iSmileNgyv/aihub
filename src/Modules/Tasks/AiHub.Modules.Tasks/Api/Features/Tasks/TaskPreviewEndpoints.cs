using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Tasks.Api.Features.Tasks;

internal sealed class TaskPreviewEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(TaskRoutes.Item + "/preview", async ([FromRoute(Name = TaskRoutes.Id)] string id,
                TaskAccess access, IAuthorizer auth, ITaskPreviewLifecycle previews, CancellationToken ct) =>
            {
                var (tenant, project) = await ScopeAsync(id, access, auth, ProjectPermissions.Read, ct);
                return TypedResults.Ok(await previews.GetAsync(tenant, project, id, ct));
            })
            .RequireTaskPermission(TaskPermissions.Read).WithName("getTasksPreview");

        routes.MapPost(TaskRoutes.Item + "/preview", async ([FromRoute(Name = TaskRoutes.Id)] string id, TaskPreviewInput body,
                TaskAccess access, IAuthorizer auth, ITaskPreviewLifecycle previews, CancellationToken ct) =>
            {
                if (body.Open is not { } open)
                    throw Problems.Validation(new Dictionary<string, string[]> { ["open"] = ["Use true to open or false to sleep."] });
                var (tenant, project) = await ScopeAsync(id, access, auth, ProjectPermissions.Read, ct, changing: true);
                return TypedResults.Ok(await previews.SetOpenAsync(tenant, project, id, open, ct));
            })
            .RequireTaskPermission(TaskPermissions.Input).WithName("postTasksPreview");
    }

    private static async Task<(string Tenant, string Project)> ScopeAsync(string id, TaskAccess access, IAuthorizer auth,
        PermissionKey permission, CancellationToken ct, bool changing = false)
    {
        var caller = await access.CallerAsync(ct);
        var task = await access.GetAsync(caller, id, ct);
        var project = task.ProjectId ?? throw Problems.NotFound("The task has no project");
        var resource = new ResourceRef(ProjectPermissions.Resource, project);
        var canRead = await auth.CanAsync(caller, permission, resource, ct);
        if (changing && !await auth.CanAsync(caller, ProjectPermissions.Runtime, resource, ct))
            canRead = canRead && await auth.CanAsync(caller, TaskPermissions.Preview, resource, ct);
        if (!canRead)
            throw Problems.Forbidden("Forbidden", "You cannot access this project's preview.");

        return (caller.TenantId, project);
    }
}

internal sealed record TaskPreviewInput(bool? Open);
