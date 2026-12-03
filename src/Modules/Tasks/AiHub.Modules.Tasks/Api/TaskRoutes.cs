using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Tasks.Api;

internal static class TaskRoutes
{
    public const string Collection = "/tasks";
    public const string Id = "task_id";
    public const string Item = Collection + "/{" + Id + "}";

    public static RouteHandlerBuilder RequireTaskPermission(this RouteHandlerBuilder endpoint, PermissionKey permission) =>
        endpoint.RequirePermission(permission, ResourceAsync).WithIdempotencyAccessCheck(EnsureOwnerAsync);

    private static async ValueTask<ResourceRef?> ResourceAsync(EndpointFilterInvocationContext context)
    {
        await EnsureOwnerAsync(context.HttpContext);
        return new ResourceRef(TaskPermissions.Resource, (string)context.HttpContext.GetRouteValue(Id)!);
    }

    private static async Task EnsureOwnerAsync(HttpContext http)
    {
        var id = (string)http.GetRouteValue(Id)!;
        var access = http.RequestServices.GetRequiredService<TaskAccess>();
        var caller = await access.CallerAsync(http.RequestAborted);
        if (!await access.IsOwnerAsync(caller, id, http.RequestAborted))
            throw Problems.NotFound("Task not found");
    }
}
