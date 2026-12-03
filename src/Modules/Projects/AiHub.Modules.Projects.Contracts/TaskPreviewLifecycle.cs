namespace AiHub.Modules.Projects.Contracts;

public sealed record TaskPreviewStatus(string TaskId, string State, string? PreviewUrl, string? Message, string? ErrorCode, string? WorktreeId = null);

public interface ITaskPreviewLifecycle
{
    Task RegisterAsync(string tenantId, string projectId, string taskId, string worktreeId, CancellationToken cancellationToken);
    Task RemoveAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken);
    Task<TaskPreviewStatus> GetAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken);
    Task<TaskPreviewStatus> SetOpenAsync(string tenantId, string projectId, string taskId, bool open, CancellationToken cancellationToken);
    Task<string?> WorkspaceAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken);
}
