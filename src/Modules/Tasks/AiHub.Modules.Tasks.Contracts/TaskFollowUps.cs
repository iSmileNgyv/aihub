using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Tasks.Contracts;

/// <summary>A check on the work of a task (build, tests) as the pull request shows it.</summary>
public sealed record TaskCheck(string Name, string Status, string? Summary);

public interface ITaskFollowUps
{
    /// <summary>Sends text to the task's agent as a follow-up message (resumes a finished task).</summary>
    Task SendAsync(Subject caller, string taskId, string content, CancellationToken cancellationToken);

    /// <summary>Whether a task can still alter its worktree before it returns for review.</summary>
    Task<bool> IsEditingAsync(string tenantId, string taskId, CancellationToken cancellationToken) => Task.FromResult(false);

    /// <summary>Test results recorded for the task, as checks.</summary>
    Task<IReadOnlyList<TaskCheck>> ChecksAsync(string tenantId, string taskId, CancellationToken cancellationToken);
}
