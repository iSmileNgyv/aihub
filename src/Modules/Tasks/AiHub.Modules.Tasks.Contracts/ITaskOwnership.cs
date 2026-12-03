using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Tasks.Contracts;

/// <summary>Checks ownership independently of tenant and resource role permissions.</summary>
public interface ITaskOwnership
{
    Task<bool> IsOwnerAsync(Subject caller, string taskId, CancellationToken ct);

    Task<string[]> OwnedIdsAsync(Subject caller, string[] taskIds, CancellationToken ct);
}
