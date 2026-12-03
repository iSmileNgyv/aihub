using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Tasks.Contracts;

public sealed record TaskLaunchEngine(string? Kind, string? Provider, string? Model, string? Effort, string? AccountId);

public sealed record TaskLaunchBudget(string? MaxCost, long? MaxTurns, long? MaxMinutes);

/// <summary>What another module (work items) asks the Tasks module to run: the same input the AI panel sends.</summary>
public sealed record TaskLaunch(string AgentId, string Input, string? ProjectId = null, TaskLaunchEngine? Engine = null,
    TaskLaunchBudget? Budget = null, string? TaskId = null, string[]? ResourceIds = null, string? Mode = null);

public sealed record LaunchedTask(string Id, string AgentId, string? ProjectId, string Status, DateTimeOffset CreatedAt);

/// <summary>Where a task stands, as work items follow it. <paramref name="Status"/> uses the task wire names (<c>running</c>, <c>succeeded</c>…).</summary>
public sealed record TaskProgress(string TaskId, string Status, string? UserId = null);

/// <summary>What a finished (or running) task reports to the feature that started it. <paramref name="Cost"/> is USD as the task shows it.</summary>
public sealed record TaskOutcome(string TaskId, string? ProjectId, string Status, string? Summary, string Cost);

public interface ITaskLauncher
{
    /// <summary>
    /// Creates an agent task for <paramref name="caller"/> through the same path as <c>POST /tasks</c>; the agent runs within
    /// the caller's permissions. Failures are <c>ProblemException</c>s.
    /// </summary>
    Task<LaunchedTask> LaunchAsync(Subject caller, TaskLaunch launch, CancellationToken cancellationToken);

    /// <summary>The task's current status, final answer and cost; <c>null</c> when it does not belong to the caller.</summary>
    Task<TaskOutcome?> OutcomeAsync(Subject caller, string taskId, CancellationToken cancellationToken);

    Task<IReadOnlyList<TaskProgress>> ProgressAsync(string tenantId, IReadOnlyCollection<string> taskIds, CancellationToken cancellationToken);
}
