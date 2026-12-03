using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Resources.Contracts;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Tasks.Api.Features.Tasks;

internal sealed class TaskResourceEndpoints : IEndpoint
{
    private const string Route = TaskRoutes.Item + "/resources";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Route, async ([FromRoute(Name = TaskRoutes.Id)] string id, TaskAccess access, ITaskResources resources, CancellationToken ct) =>
            {
                var task = await ResolveAsync(id, access, ct);
                return TypedResults.Ok(task is null ? [] : await resources.UsageAsync(task, ct));
            })
            .RequireTaskPermission(TaskPermissions.Read).WithName("getTaskResources");

        routes.MapPost(Route, async ([FromRoute(Name = TaskRoutes.Id)] string id, AttachTaskResource input,
                TaskAccess access, ITaskResources resources, CancellationToken ct) =>
            {
                if (input.ResourceId is not { Length: > 0 and <= 120 } || string.IsNullOrWhiteSpace(input.ResourceId))
                    throw Problems.BadRequest("invalid_resource_selection", "Choose a resource");
                var task = await ResolveAsync(id, access, ct)
                    ?? throw Problems.BadRequest("resource_project_required", "Select a project to attach resources");
                return TypedResults.Ok(await resources.AttachAsync(task, input.ResourceId, ct));
            })
            .RequireTaskPermission(TaskPermissions.Input).WithoutIdempotency().WithName("attachTaskResource");
    }

    private static async Task<ResourceTask?> ResolveAsync(string id, TaskAccess access, CancellationToken ct)
    {
        var caller = await access.CallerAsync(ct);
        var task = await access.GetAsync(caller, id, ct);
        return task.ProjectId is { } project ? new(task.TenantId, project, id, caller.Id) : null;
    }
}

internal sealed record AttachTaskResource(string? ResourceId);
