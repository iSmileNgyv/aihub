namespace AiHub.Modules.Repos.Contracts;

/// <summary>A pull request opened for a task. <paramref name="State"/> is <c>open</c>, <c>merged</c> or <c>closed</c>.</summary>
public sealed record TaskPullRequest(string TaskId, string PullRequestId, string State);

public interface ITaskPullRequests
{
    /// <summary>The latest pull request of each given task (tasks without one are absent).</summary>
    Task<IReadOnlyList<TaskPullRequest>> ForTasksAsync(string tenantId, IReadOnlyCollection<string> taskIds, CancellationToken cancellationToken);
}
