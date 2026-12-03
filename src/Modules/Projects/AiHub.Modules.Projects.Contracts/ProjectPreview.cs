using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Projects.Contracts;

public sealed record ProjectPreview(string? Ref, string? TaskId, string? BaseRef, bool CanSwitch)
{
    public string? FollowingTaskId => Ref != BaseRef ? TaskId : null;

    public static ProjectPreview Editing(string branch, string taskId, string baseRef) => new(branch, taskId, baseRef, false);

    public ProjectPreview ReadyForReview() => this with { CanSwitch = true };

    public ProjectPreview SwitchTo(string branch) => this with { Ref = branch };

    public static ProjectPreview OnBase(string branch) => new(branch, null, null, false);

    public static ProblemException LegacyCheckoutInUse() =>
        new(409, "legacy_checkout_in_use", "A task started before worktree isolation is still using the base checkout");
}

/// <summary>Runtime state for the single worktree mounted by a project's preview.</summary>
public interface IProjectPreview
{
    Task<ProjectPreview> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken);
    Task SetAsync(string tenantId, string projectId, ProjectPreview preview, bool restart, CancellationToken cancellationToken);
    Task<string?> DependencyFingerprintAsync(string tenantId, string projectId, CancellationToken cancellationToken);
}

/// <summary>Repos owns branch switches and validates that the worktree is safe to switch.</summary>
public interface IPreviewBranchSwitch
{
    Task SwitchAsync(Subject caller, string projectId, bool followTask, CancellationToken cancellationToken);
}
