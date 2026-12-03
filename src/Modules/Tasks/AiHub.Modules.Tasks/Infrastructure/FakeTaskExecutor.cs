using System.Globalization;
using System.Text.Json;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Domain;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Tasks.Infrastructure;

internal sealed class FakeTaskExecutor(IOptions<TaskExecutionOptions> options, TaskJournal journal) : ITaskExecutor
{
    private const string Read = "fs.read";
    private const string Write = "fs.write";
    private const string Run = "exec.run";
    private const string ReadRisk = "read";
    private const string ApprovalPolicy = "approval_policy";
    private const string Ask = "ask";
    private const string Deny = "deny";
    internal const string FakeAnswer = "Display names are normalized in the name normalizer; it keeps surrounding whitespace.";
    internal const string FakePlan = "- [ ] Trim surrounding whitespace in the normalizer\n- [ ] Add regression tests for blank names";

    public async ValueTask<ExecutionResult> RunAsync(TaskExecution execution, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var task = execution.Task;
        var now = execution.Now;
        var budget = execution.Definition.Budget;
        if (budget?.MaxTurns is <= 0 || budget?.MaxMinutes is { } minutes
            && (now - (task.StartedAt ?? now)).TotalMinutes >= minutes
            || decimal.TryParse(budget?.MaxCost, CultureInfo.InvariantCulture, out var maxCost) && maxCost <= 0)
        {
            return new ExecutionResult(ExecutionOutcome.LimitReached, "The task reached its execution budget.");
        }

        switch (execution.Stage)
        {
            case ExecutionStage.Plan:
                var state = task.ReadState();
                switch (TaskModes.Effective(execution.Definition, state))
                {
                    case TaskModes.Ask:
                        journal.Append(task, now, TaskEvents.Message, TaskEvents.Agent, new MessageData(FakeAnswer));
                        return new ExecutionResult(ExecutionOutcome.Succeeded, FakeAnswer, SummaryAsMessage: false);
                    case TaskModes.Plan:
                        state.Plan = FakePlan;
                        task.WriteState(state);
                        journal.Append(task, now, TaskEvents.Plan, TaskEvents.Agent, new PlanData(PlanStates.Proposed, FakePlan, PlanText.Steps(FakePlan)));
                        return new ExecutionResult(ExecutionOutcome.WaitingPlan, "The plan is ready for your approval.");
                }

                if (options.Value.FakeWaitForInput && task.LatestInput is null)
                {
                    return new ExecutionResult(ExecutionOutcome.WaitingInput, "Additional input is required.");
                }

                journal.Append(task, now, TaskEvents.Message, TaskEvents.Agent,
                    new MessageData("I’ll inspect how display names are normalized, then add regression tests."));
                return ContinueAt(ExecutionStage.ReadCall);

            case ExecutionStage.ReadCall:
                journal.Append(task, now, TaskEvents.ToolCall, TaskEvents.Agent,
                    new ToolCallData(CallId(Read), Read, new { path = FakeCodingRun.SourcePath }, ReadRisk));
                return ContinueAt(ExecutionStage.ReadResult);

            case ExecutionStage.ReadResult:
                journal.Append(task, now, TaskEvents.ToolResult, TaskEvents.Agent,
                    new ToolResultData(CallId(Read), true, new { content = FakeCodingRun.OriginalSource }, DurationMs()));
                journal.Append(task, now, TaskEvents.Message, TaskEvents.Agent,
                    new MessageData("The normalizer keeps surrounding whitespace. I’ll trim it and check how blank names behave."));
                return ContinueAt(ExecutionStage.WriteCall);

            case ExecutionStage.WriteCall:
                var input = new { paths = FakeCodingRun.Changes.Select(change => change.Path).ToArray() };
                var policy = WritePolicy(execution.Definition.AgentDefinition);
                if (policy == Deny)
                {
                    return new ExecutionResult(ExecutionOutcome.Failed, "Agent policy denied the file changes.");
                }

                if (policy == Ask && task.ApprovedInput is null)
                {
                    return new ExecutionResult(ExecutionOutcome.WaitingApproval, "Approval required to update two files.", Write,
                        JsonSerializer.SerializeToElement(input, TaskWire.Json));
                }

                journal.Append(task, now, TaskEvents.ToolCall, TaskEvents.Agent,
                    new ToolCallData(CallId(Write), Write, input, ApprovalRisks.Write));
                return ContinueAt(ExecutionStage.WriteResult);

            case ExecutionStage.WriteResult:
                journal.Append(task, now, TaskEvents.ToolResult, TaskEvents.Agent,
                    new ToolResultData(CallId(Write), true, new { files_written = FakeCodingRun.Changes.Count }, DurationMs()));
                foreach (var change in FakeCodingRun.Changes)
                {
                    await journal.RecordFileAsync(task, now, change.ToRow(task.Id), cancellationToken);
                }

                return ContinueAt(ExecutionStage.TestCall);

            case ExecutionStage.TestCall:
                journal.Append(task, now, TaskEvents.ToolCall, TaskEvents.Agent,
                    new ToolCallData(CallId(Run), Run, new { command = FakeCodingRun.TestCommand }, ReadRisk));
                return ContinueAt(ExecutionStage.TestResult);

            case ExecutionStage.TestResult:
                var test = new FakeTestRun(execution.PreviousStepAt ?? now, now, DurationMs());
                journal.Append(task, now, TaskEvents.ToolResult, TaskEvents.Agent,
                    new ToolResultData(CallId(Run), false, new { exit_code = 1, stdout = FakeCodingRun.TestOutput }, test.DurationMs,
                        new ErrorData("tests_failed", FakeCodingRun.FailureMessage, false)));
                journal.RecordTest(task, id => test.ToData(id, task.Id));
                return ContinueAt(ExecutionStage.Finish);

            case ExecutionStage.Finish:
                return new ExecutionResult(ExecutionOutcome.Succeeded, FakeCodingRun.Summary);

            default:
                throw new InvalidOperationException("Unknown fake execution stage.");
        }

        string CallId(string tool) => string.Create(CultureInfo.InvariantCulture, $"fake-{task.Attempt}-{tool}");
        int DurationMs() => (int)(now - (execution.PreviousStepAt ?? now)).TotalMilliseconds;
    }

    private static string? WritePolicy(JsonElement agent) =>
        agent.TryGetProperty(ApprovalPolicy, out var policy) && policy.ValueKind == JsonValueKind.Object
            && policy.TryGetProperty(ApprovalRisks.Write, out var write) && write.ValueKind == JsonValueKind.String
            ? write.GetString()
            : null;

    private static ExecutionResult ContinueAt(ExecutionStage stage) => new(ExecutionOutcome.Continue, NextStage: stage);
}
