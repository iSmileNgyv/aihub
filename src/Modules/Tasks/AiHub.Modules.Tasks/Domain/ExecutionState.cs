using System.Text.Json;

namespace AiHub.Modules.Tasks.Domain;

internal sealed record PermissionDecision(string RequestId, bool Allow, string? Reason);

internal sealed record VpsToolCall(string Tool, JsonElement Input);

/// <summary>What the real executor remembers about a task between polling steps (stored as json on the task row).</summary>
internal sealed class ExecutionState
{
    public const string ReviewPending = "pending";
    public const string ReviewAccepted = "accepted";
    public const string ReviewRejected = "rejected";

    public string? JobId { get; set; }
    public string? VpsRunnerId { get; set; }
    public Dictionary<string, VpsToolCall> VpsApprovals { get; set; } = [];
    public Dictionary<string, string> VpsJobs { get; set; } = [];
    public string? RunnerId { get; set; }
    public string? WorktreeId { get; set; }
    public long Cursor { get; set; }
    public string? Session { get; set; }

    /// <summary>The agent account of the running step, where it came from (own, pool) and when the step started.</summary>
    public string? AccountId { get; set; }
    public string? PoolUsageId { get; set; }
    public string? AccountSource { get; set; }
    public DateTimeOffset? StepStartedAt { get; set; }

    /// <summary>Accounts that hit a usage limit during this run; the step is retried with the next account.</summary>
    public List<string> ExcludedAccounts { get; set; } = [];

    /// <summary>Git tree of the worktree before the agent first ran; changes are measured and reverted against it.</summary>
    public string? BaselineTree { get; set; }
    public string? SubmittedCommit { get; set; }
    public string? AttemptPrompt { get; set; }
    public string? SentInput { get; set; }
    public List<PermissionDecision> Decisions { get; set; } = [];

    /// <summary>Approval id to the CLI's permission request id, while the approval is pending.</summary>
    public Dictionary<string, string> Approvals { get; set; } = [];
    public string? Review { get; set; }

    /// <summary>Overrides the task's requested mode once a plan is approved (the same agent then continues as <c>agent</c>).</summary>
    public string? Mode { get; set; }

    /// <summary>The plan the agent proposed (or the user's edit of it) and the last agent message of the run (plan fallback).</summary>
    public string? Plan { get; set; }
    public string? LastMessage { get; set; }

    /// <summary>The task's own branch (<c>task/&lt;id&gt;</c>) and its pull request, when the project's repository is under version control.</summary>
    public string? Branch { get; set; }
    public string? PullRequestId { get; set; }
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedTokens { get; set; }
    public decimal Cost { get; set; }

    /// <summary>Set when the hub asked the agent to stop because a cost or pool quota limit was reached; the task then pauses with this reason.</summary>
    public string? LimitReason { get; set; }
    public DateTimeOffset? QuotaCheckedAt { get; set; }
    public List<string> Paths { get; set; } = [];

    public static ExecutionState Read(string? json) =>
        json is null ? new ExecutionState() : JsonSerializer.Deserialize<ExecutionState>(json, TaskWire.Json)!;

    public string Write() => JsonSerializer.Serialize(this, TaskWire.Json);
}
