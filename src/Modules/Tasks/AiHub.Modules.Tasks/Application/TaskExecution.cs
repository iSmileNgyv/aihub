using System.Text.Json;
using AiHub.Modules.Tasks.Domain;

namespace AiHub.Modules.Tasks.Application;

internal sealed class TaskExecutionOptions
{
    public const string Section = "Tasks";
    public bool UseFakeExecutor { get; set; }
    public int? FakeStepDelayMs { get; set; }
    public TimeSpan FakeStepDelay { get; set; } = TimeSpan.FromMilliseconds(850);
    public TimeSpan StepDelay => FakeStepDelayMs is { } milliseconds
        ? TimeSpan.FromMilliseconds(milliseconds)
        : UseFakeExecutor ? FakeStepDelay : TimeSpan.FromMilliseconds(PollIntervalMs);
    public bool FakeWaitForInput { get; set; }
    public int PollIntervalMs { get; set; } = 500;
    public int AgentTimeoutMinutes { get; set; } = 60;
    // Standard short-context OpenAI API-equivalent USD rates per million tokens.
    public Dictionary<string, CodexTokenPrice> CodexPrices { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gpt-6.2-sol"] = new() { Input = 2m, Cached = 0.10m, Output = 10m },
        ["gpt-6.1-sol"] = new() { Input = 2m, Cached = 0.10m, Output = 10m },
    };
}

internal sealed class CodexTokenPrice
{
    public decimal Input { get; set; }
    public decimal Cached { get; set; }
    public decimal Output { get; set; }
    public bool Configured => Input > 0 && Cached >= 0 && Output > 0;

    public decimal Cost(long input, long cached, long output)
    {
        var cachedInput = Math.Clamp(cached, 0, Math.Max(0, input));
        return ((Math.Max(0, input) - cachedInput) * Input + cachedInput * Cached + Math.Max(0, output) * Output)
            / 1_000_000m;
    }
}

internal sealed record TaskExecution(TaskSaga Task, TaskDefinition Definition, ExecutionStage Stage,
    DateTimeOffset Now, DateTimeOffset? PreviousStepAt);

internal enum ExecutionStage
{
    Plan, ReadCall, ReadResult, WriteCall, WriteResult, TestCall, TestResult, Finish,

    /// <summary>Real executor: read the runner job's new events, answer permission requests, detect the end.</summary>
    Poll,
}

internal enum ExecutionOutcome
{
    Succeeded, WaitingInput, WaitingApproval, WaitingPlan, Failed, LimitReached, Continue, Superseded,
}

internal sealed record ExecutionResult(ExecutionOutcome Outcome, string? Summary = null, string? Tool = null,
    JsonElement? ApprovalInput = null, ExecutionStage? NextStage = null, string? RequestId = null, bool SummaryAsMessage = true, string? ErrorCode = null);

internal interface ITaskExecutor
{
    ValueTask<ExecutionResult> RunAsync(TaskExecution execution, CancellationToken cancellationToken);
}
