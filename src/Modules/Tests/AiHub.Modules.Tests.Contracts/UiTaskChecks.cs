namespace AiHub.Modules.Tests.Contracts;

public sealed record UiTaskCheck(string Name, string Status, string Summary, string? RunId);

public interface IUiTaskChecks
{
    Task RunBeforeReviewAsync(string tenantId, string projectId, string taskId, string ownerId, string branch, string? commit, CancellationToken ct);
    Task<IReadOnlyList<UiTaskCheck>> ReadAsync(string tenantId, string projectId, string taskId, CancellationToken ct);
}
