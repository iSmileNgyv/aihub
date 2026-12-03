using AiHub.Modules.Resources.Contracts;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AiHub.Modules.Tasks.Domain;

internal enum TaskStatus
{
    Queued, Running, WaitingApproval, WaitingInput, Paused, Succeeded, Failed, Cancelled, WaitingPlanApproval,
}

internal enum StopReason
{
    Done, Limit, Cancelled, Error,
}

internal static class TaskWire
{
    public static JsonSerializerOptions Json { get; } = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    public static string SequenceCursor(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static long ReadSequence(string? value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seq) ? seq : 0;

    public static bool IsTerminal(TaskStatus status) =>
        status is TaskStatus.Succeeded or TaskStatus.Failed or TaskStatus.Cancelled or TaskStatus.Paused;
}

internal sealed record TaskEngine(string? Kind, string? Provider, string? Model,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Effort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccountId);

internal sealed record TaskBudget(string? MaxCost, long? MaxTurns, long? MaxMinutes);

internal sealed record TaskDefinition(TaskEngine Engine, TaskBudget? Budget,
    JsonElement AgentDefinition, string Input, string? WebhookUrl, string? Mode = null, bool Manual = false, ResourceSelection[]? Resources = null);

internal sealed record TaskView(string Id, string AgentId, int AgentVersion, string? ConversationId, string? ProjectId,
    TaskStatus Status, TaskEngine Engine, StopReason? StopReason, string? Summary, string Cost, TaskUsage Usage,
    DateTimeOffset CreatedAt, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? Review = null, string Mode = TaskModes.Agent,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Prompt = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Manual = false);

internal sealed record TaskUsage(long InputTokens, long OutputTokens, long CachedTokens, long RunnerSeconds, string Cost)
{
    public static TaskUsage Empty { get; } = new(0, 0, 0, 0, "0");
}

internal sealed record TaskEventView(string Id, long Seq, DateTimeOffset At, string Kind, string Actor, JsonElement Data);

internal sealed class TaskEventRow
{
    public required string TaskId { get; init; }
    public required string Id { get; init; }
    public required long Seq { get; init; }
    public required DateTimeOffset At { get; init; }
    public required string Kind { get; init; }
    public required string Actor { get; init; }
    public required string Data { get; init; }
    public string? Approval { get; init; }

    public TaskEventView ToView() => new(Id, Seq, At, Kind, Actor,
        JsonSerializer.Deserialize<JsonElement>(Data));
}

internal static class TaskEvents
{
    public const string Status = "status";
    public const string Thinking = "thinking";
    public const string Log = "log";
    public const string Usage = "usage";
    public const string Message = "message";
    public const string ToolCall = "tool_call";
    public const string ToolResult = "tool_result";
    public const string FileChange = "file_change";
    public const string Progress = "progress";
    public const string Checkpoint = "checkpoint";
    public const string Approval = "approval";
    public const string Plan = "plan";
    public const string Error = "error";
    public const string Agent = "agent";
    public const string User = "user";
    public const string System = "system";
    public const string Requested = "requested";
}

internal sealed record StatusData(TaskStatus Status, StopReason? Reason);
internal sealed record MessageData(string Content, string Format = "text",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StreamId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? StreamMode = null);
internal sealed record ToolCallData(string CallId, string Tool, object Input, string Risk);
internal sealed record ToolResultData(string CallId, bool Ok, object Output, int DurationMs, ErrorData? Error = null);
internal sealed record FileChangeData(string Path, string? OldPath, string Change, int Additions, int Deletions);
internal sealed record ProgressData(int Percent, string Text);
internal sealed record CheckpointData(string CheckpointId, string Label, string? Commit, int Turn);
internal sealed record ApprovalData(string ApprovalId, string State, string Tool, string Risk, string? DecidedBy);
internal sealed record PlanStep(string Text);

/// <param name="State"><c>proposed</c>, <c>approved</c> (the user may have edited it) or <c>rejected</c>.</param>
internal sealed record PlanData(string State, string Content, IReadOnlyList<PlanStep> Steps);

internal static class TaskModes
{
    public const string Agent = "agent";
    public const string Plan = "plan";
    public const string Ask = "ask";

    public static string Effective(TaskDefinition definition, ExecutionState state) => state.Mode ?? definition.Mode ?? Agent;
}

internal static class PlanStates
{
    public const string Proposed = "proposed";
    public const string Approved = "approved";
    public const string Rejected = "rejected";
}

internal static class PlanDecisions
{
    public const string Approve = "approve";
    public const string Reject = "reject";
}

internal static partial class PlanText
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^\s*(?:[-*+]\s+(?:\[[ xX]\]\s+)?|\d+[.)]\s+)(\S.*)$", System.Text.RegularExpressions.RegexOptions.Multiline)]
    private static partial System.Text.RegularExpressions.Regex Item();

    /// <summary>The checklist or list items of a markdown plan; empty when the text is free-form.</summary>
    public static IReadOnlyList<PlanStep> Steps(string content) =>
        Item().Matches(content).Select(match => new PlanStep(match.Groups[1].Value.Trim())).ToList();
}

internal sealed record ErrorData(string Code, string Message, bool Retryable);
