using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Tasks.Contracts;

namespace AiHub.Modules.Tenancy.Features.Shared;

internal static class PrivateTaskResource
{
    public static async Task EnsureVisibleAsync(ITaskOwnership tasks, Subject caller, ResourceRef? resource, CancellationToken ct)
    {
        if (resource is { Type: TaskPermissions.Resource } task && !await tasks.IsOwnerAsync(caller, task.Id, ct))
            throw Problems.NotFound("Task not found");
    }
}
