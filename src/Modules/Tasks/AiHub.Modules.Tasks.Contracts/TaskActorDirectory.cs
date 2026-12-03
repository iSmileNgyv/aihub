using System.Text.Json;

namespace AiHub.Modules.Tasks.Contracts;

public interface ITaskActorDirectory
{
    Task<JsonElement> GetSubmittedChangesAsync(string tenantId, string projectId, string taskId, string userId, CancellationToken ct);

    Task<(string UserId, bool Succeeded)?> GetCreatorAsync(string tenantId, string projectId, string taskId, CancellationToken ct);
}
