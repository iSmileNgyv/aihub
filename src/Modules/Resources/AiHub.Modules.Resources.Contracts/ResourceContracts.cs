using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Resources.Contracts;

public static class ResourcePermissions
{
    public static readonly PermissionKey Read = new("resources.read");
    public static readonly PermissionKey Upload = new("resources.upload");

    public static ModuleAuthorizationManifest Manifest { get; } = new("resources",
        [new(Read, "Browse tenant resources", RoleSet.Everyone), new(Upload, "Upload tenant resources", RoleSet.Collaborators)], []);
}

public enum ResourceStatus { Queued, Processing, Ready, Failed }
public enum ResourceActor { User, Agent }
public enum ResourceOutcome { Accepted, Merged, Rejected }

public sealed record ResourceCard(string Id, string Name, string Type, string Folder, string[] Tags, string? ProjectId,
    int Version, ResourceStatus Status, string? Summary, int EstimatedTokens, DateTimeOffset CreatedAt, string? Error, string Scope = "workspace");
public sealed record ResourcePartIndex(string Key, string Label, int EstimatedTokens, bool Query);
public sealed record ResourcePart(string Key, string Label, string? Text, string? JpegBase64, int EstimatedTokens);
public sealed record ResourceUsage(string Id, string TaskId, string ResourceId, int Version, string? Part,
    int EstimatedTokens, string ActorId, ResourceActor ActorKind, DateTimeOffset OccurredAt, string? ResourceName = null);
public sealed record ResourceSuggestion(ResourceCard Card, bool UsefulInSimilarTasks);
public sealed record ResourceSelection(string Id, int Version);
public sealed record ResourceTask(string TenantId, string ProjectId, string TaskId, string UserId);
public sealed record ResourceAgent(string TenantId, string ProjectId, string TaskId, string UserId, string AgentId, string RunId);

/// <summary>Implemented by Tasks using current task membership and the runner job lifecycle.</summary>
public interface IResourceTaskAccess
{
    Task<bool> CanAccessAsync(ResourceTask task, bool write, CancellationToken ct);
    Task<IReadOnlySet<string>> VisibleAsync(string tenantId, string userId, IReadOnlyList<string> taskIds, CancellationToken ct);
    Task<bool> IsCurrentRunAsync(ResourceAgent agent, CancellationToken ct);
}

public interface ITaskResources
{
    Task<IReadOnlyList<ResourceSuggestion>> SuggestAsync(string tenantId, string projectId, string userId, string query, CancellationToken ct);
    Task<ResourceSelection[]> ResolveSelectionsAsync(string tenantId, string projectId, string userId, IReadOnlyList<string> resourceIds, CancellationToken ct);
    Task AttachSelectionsAsync(ResourceTask task, IReadOnlyList<ResourceSelection> selections, CancellationToken ct);
    Task<IReadOnlyList<ResourceCard>> AttachedCardsAsync(ResourceTask task, CancellationToken ct);
    Task<ResourceUsage> AttachAsync(ResourceTask task, string resourceId, CancellationToken ct);
    Task<IReadOnlyList<ResourceUsage>> UsageAsync(ResourceTask task, CancellationToken ct);
    Task<IReadOnlyList<string>> SummariesAsync(ResourceTask task, CancellationToken ct);
    Task RecordOutcomeAsync(string tenantId, string projectId, string taskId, string taskText, ResourceOutcome outcome, CancellationToken ct);
    string IssueAgentToken(ResourceAgent agent, TimeSpan lifetime);
}
