namespace AiHub.Modules.Repos.Contracts;

public sealed record RepoBranch(string Name, string Head);

/// <summary>The branches (with their head commit) and tags/releases a project can deploy from.</summary>
public sealed record RepoRefs(IReadOnlyList<RepoBranch> Branches, IReadOnlyList<string> Tags);

public interface IRepoRefs
{
    Task<RepoRefs> ListAsync(string tenantId, string projectId, CancellationToken cancellationToken);
}

/// <summary>Published (Wolverine) when a pull request is merged into <paramref name="TargetBranch"/>.</summary>
public sealed record PullRequestMerged(string TenantId, string ProjectId, string PullRequestId, string TargetBranch, string? Commit, string? MergedBy);
