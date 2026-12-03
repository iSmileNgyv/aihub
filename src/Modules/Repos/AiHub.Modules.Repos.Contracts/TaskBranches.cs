namespace AiHub.Modules.Repos.Contracts;

/// <summary>The branch a task works on: <c>task/&lt;id&gt;</c>, created from <see cref="BaseBranch"/>.</summary>
public sealed record TaskBranchInfo(string Branch, string BaseBranch, string? WorktreeId = null);

/// <summary>What the agent produced, as the pull request needs it.</summary>
public sealed record TaskSubmission(
    string TenantId, string ProjectId, string TaskId, string Title, string? Description, string AgentId, string AgentName, string? OwnerId = null, bool Manual = false);

/// <summary>
/// <paramref name="Changed"/> is false when the agent left the work tree clean (nothing to commit, no pull request).
/// </summary>
public sealed record TaskSubmitResult(bool Changed, string? PullRequestId, int? Number, string? Commit);

/// <summary>
/// The Tasks module's view of the repository: each task runs on its own branch, its work is committed once when it reaches
/// review and a pull request is opened automatically. Failures are <c>ProblemException</c>s with a VCS code.
/// </summary>
public interface ITaskBranches
{
    /// <summary>Checks out <c>task/&lt;id&gt;</c> (creating it from the current branch on first use) in its own worktree.</summary>
    Task<TaskBranchInfo> BeginAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken);

    /// <summary>
    /// Commits the task's changes as one commit on its branch, and opens (or updates) the pull request.
    /// </summary>
    Task<TaskSubmitResult> SubmitAsync(TaskSubmission submission, CancellationToken cancellationToken);

    /// <summary>Closes the task preview and removes its worktree, retaining the branch.</summary>
    Task ReleaseAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken);

    /// <summary>Rejects the task's work: closes its pull request and deletes the branch.</summary>
    Task DiscardAsync(string tenantId, string projectId, string taskId, CancellationToken cancellationToken);
}
