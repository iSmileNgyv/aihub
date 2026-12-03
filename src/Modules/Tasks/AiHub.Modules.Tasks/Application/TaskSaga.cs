global using TaskSaga = AiHub.Modules.Tasks.Application.TaskLifecycle.TaskSaga;
using AiHub.Modules.Resources.Contracts;

using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Wolverine;
using TaskStatus = AiHub.Modules.Tasks.Domain.TaskStatus;

namespace AiHub.Modules.Tasks.Application;

internal sealed record BeginTask(string Id, int Attempt, ExecutionStage Stage = ExecutionStage.Plan);
internal sealed record ExecuteTaskStep(string Id, int Attempt, ExecutionStage Stage = ExecutionStage.Plan,
    DateTimeOffset? PreviousStepAt = null);
internal sealed record CancelTask(string Id);
internal sealed record ResumeTask(string Id, string? FromCheckpoint, TaskBudget? Budget, string? Note);
internal sealed record SubmitTaskInput(string Id, string Content, string? RequestId = null);
internal sealed record SubmitManualTask(string Id, string Author);
internal sealed record ReviewTask(string Id, string Decision);
internal sealed record DecideTaskPlan(string Id, string Decision, string? Plan);

// Wolverine discovers nested public handlers while the enclosing module type keeps them assembly-internal.
internal static class TaskLifecycle
{
    public sealed class TaskSaga : Saga
    {
        public required string Id { get; init; }
        public required string TenantId { get; init; }
        public required string UserId { get; init; }
        public required string AgentId { get; init; }
        public required int AgentVersion { get; init; }
        public string? ProjectId { get; init; }
        public required string Definition { get; set; }
        public required DateTimeOffset CreatedAt { get; init; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? FinishedAt { get; set; }
        public TaskStatus Status { get; set; }
        public StopReason? StopReason { get; set; }
        public string? Summary { get; set; }
        public string? BaseRef { get; set; }
        public string? HeadRef { get; set; }
        public long Sequence { get; set; }
        public int Attempt { get; set; } = 1;
        public string? PendingApproval { get; set; }
        public string? ApprovedInput { get; set; }
        public string? LatestInput { get; set; }
        public string? CheckpointId { get; set; }

        /// <summary>Json <see cref="ExecutionState"/> of a real (runner) execution; null for the fake executor.</summary>
        public string? Execution { get; set; }

        public ExecutionState ReadState() => ExecutionState.Read(Execution);

        public void WriteState(ExecutionState state) => Execution = state.Write();

        public TaskDefinition ReadDefinition() => JsonSerializer.Deserialize<TaskDefinition>(Definition, TaskWire.Json)!;

        public TaskView ToView(bool includePrompt = false)
        {
            var state = ReadState();
            var cost = state.Cost.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var usage = new TaskUsage(state.InputTokens, state.OutputTokens, state.CachedTokens,
                (long)((FinishedAt ?? StartedAt ?? CreatedAt) - (StartedAt ?? CreatedAt)).TotalSeconds, cost);
            var definition = ReadDefinition();
            return new TaskView(Id, AgentId, AgentVersion, null, ProjectId, Status, definition.Engine,
                StopReason, Summary, cost, usage, CreatedAt, StartedAt, FinishedAt, state.Review, definition.Mode ?? TaskModes.Agent,
                (includePrompt && Status == TaskStatus.Succeeded) || definition.Manual ? definition.Input : null, definition.Manual);
        }

        public void Transition(TaskJournal journal, DateTimeOffset now, TaskStatus status, StopReason? reason = null)
        {
            Status = status;
            StopReason = reason;
            FinishedAt = TaskWire.IsTerminal(status) ? now : null;
            journal.Append(this, now, TaskEvents.Status, TaskEvents.System, new StatusData(status, reason));
        }

        public async Task Handle(BeginTask message, TaskJournal journal, IMessageContext bus, TimeProvider clock,
            TaskStep step, TaskPluginHooks plugins, ITaskResources resources, CancellationToken ct)
        {
            if (message.Attempt != Attempt || Status != TaskStatus.Queued)
            {
                return;
            }

            var now = clock.GetUtcNow();
            if (ProjectId is { } project && ReadDefinition().Resources is { Length: > 0 } selected)
            {
                try
                {
                    await resources.AttachSelectionsAsync(new(TenantId, project, Id, UserId), selected, ct);
                }
                catch (ProblemException problem)
                {
                    journal.Append(this, now, TaskEvents.Error, TaskEvents.System,
                        new ErrorData(problem.Code, "A confirmed resource is no longer available.", false));
                    Transition(journal, now, TaskStatus.Failed);
                    return;
                }
            }

            StartedAt ??= now;
            Transition(journal, now, TaskStatus.Running);
            await plugins.StartedAsync(this, ct);
            if (message.Stage == ExecutionStage.Plan)
            {
                journal.Append(this, now, TaskEvents.Progress, TaskEvents.Agent, new ProgressData(0, "Execution started."));
            }

            await bus.ScheduleAsync(new ExecuteTaskStep(Id, Attempt, message.Stage), step.Delay);
        }

        public async Task<RequestTaskApproval?> Handle(ExecuteTaskStep message, TaskJournal journal, TaskStep step,
            IPrefixedIdGenerator ids, TimeProvider clock, IMessageContext bus, TaskJobControl control, TaskPluginHooks plugins, IResourceOwnerGrants grants, CancellationToken ct)
        {
            if (message.Attempt != Attempt || Status != TaskStatus.Running)
            {
                return null;
            }

            var now = clock.GetUtcNow();
            var result = await step.ExecuteAsync(this, message, now, control, ct);
            if (result.Outcome == ExecutionOutcome.Superseded)
            {
                return null;
            }

            Summary = result.Summary;
            switch (result.Outcome)
            {
                case ExecutionOutcome.Succeeded:
                    if (result.SummaryAsMessage)
                    {
                        journal.Append(this, now, TaskEvents.Message, TaskEvents.Agent, new MessageData(result.Summary!));
                        journal.Append(this, now, TaskEvents.Progress, TaskEvents.Agent, new ProgressData(100, "Execution finished."));
                    }

                    Transition(journal, now, TaskStatus.Succeeded, Domain.StopReason.Done);
                    break;
                case ExecutionOutcome.WaitingInput:
                    Transition(journal, now, TaskStatus.WaitingInput);
                    break;
                case ExecutionOutcome.WaitingApproval:
                    await grants.EnsureAsync(Subject.ForUser(TenantId, UserId),
                        new ResourceRef(ApprovalPermissions.Resource, Id), ApprovalPermissions.RequesterRole, ct);
                    var approval = new ApprovalSnapshot(ids.Create("apr"), Id, result.Tool!, ApprovalRisks.Write,
                        result.ApprovalInput!.Value, ApprovalStates.Pending, false, null, now);
                    PendingApproval = JsonSerializer.Serialize(approval, TaskWire.Json);
                    if (result.RequestId is not null)
                    {
                        var state = ReadState();
                        state.Approvals[approval.Id] = result.RequestId;
                        WriteState(state);
                    }

                    journal.Append(this, now, TaskEvents.Approval, TaskEvents.System,
                        new ApprovalData(approval.Id, TaskEvents.Requested, approval.Tool, approval.Risk, null), approval);
                    Transition(journal, now, TaskStatus.WaitingApproval);
                    return new RequestTaskApproval(TenantId, approval);
                case ExecutionOutcome.WaitingPlan:
                    Transition(journal, now, TaskStatus.WaitingPlanApproval);
                    break;
                case ExecutionOutcome.LimitReached:
                    SaveCheckpoint(journal, now, ids, "Budget limit");
                    Transition(journal, now, TaskStatus.Paused, Domain.StopReason.Limit);
                    break;
                case ExecutionOutcome.Failed:
                    journal.Append(this, now, TaskEvents.Error, TaskEvents.System, new ErrorData(result.ErrorCode ?? "task_execution_failed", result.Summary!, false));
                    Transition(journal, now, TaskStatus.Failed, Domain.StopReason.Error);
                    break;
                case ExecutionOutcome.Continue:
                    await bus.ScheduleAsync(new ExecuteTaskStep(Id, Attempt, result.NextStage!.Value, now), step.Delay);
                    break;
                default:
                    throw new InvalidOperationException("Unknown execution outcome.");
            }

            if (Status is TaskStatus.Succeeded or TaskStatus.Failed)
            {
                await plugins.FinishedAsync(this, ct);
            }

            return null;
        }

        public async Task<ExpireTaskApproval?> Handle(CancelTask _, TaskJournal journal, IPrefixedIdGenerator ids, TimeProvider clock,
            TaskJobControl control, TaskPluginHooks plugins, CancellationToken ct)
        {
            if (Status == TaskStatus.Cancelled)
            {
                return null;
            }

            if (TaskWire.IsTerminal(Status) && Status != TaskStatus.Paused &&
                !(Status == TaskStatus.Succeeded && ReadState().Review == ExecutionState.ReviewPending))
            {
                throw InvalidState("Only an active task can be cancelled.");
            }

            await control.CancelAsync(this, ct);
            var now = clock.GetUtcNow();
            var approval = ReadPendingApproval();
            ExpireTaskApproval? expire = null;
            if (approval is not null)
            {
                expire = new ExpireTaskApproval(TenantId, approval);
                var expired = approval with { Status = ApprovalStates.Expired };
                journal.Append(this, now, TaskEvents.Approval, TaskEvents.System,
                    new ApprovalData(approval.Id, expired.Status, approval.Tool, approval.Risk, null), expired);
            }

            PendingApproval = null;
            SaveCheckpoint(journal, now, ids, "Cancelled");
            Transition(journal, now, TaskStatus.Cancelled, Domain.StopReason.Cancelled);
            await plugins.FinishedAsync(this, ct);
            return expire;
        }

        public BeginTask Handle(ResumeTask message, TaskJournal journal, TimeProvider clock)
        {
            if (ReadDefinition().Manual || Status != TaskStatus.Cancelled && !(Status == TaskStatus.Paused && StopReason == Domain.StopReason.Limit))
            {
                throw InvalidState("Only a cancelled or budget-limited task can be resumed.");
            }

            if (message.FromCheckpoint is not null && message.FromCheckpoint != CheckpointId)
            {
                throw Problems.NotFound("Checkpoint not found");
            }

            if (message.Budget is not null)
            {
                var definition = ReadDefinition();
                var previous = definition.Budget;
                var budget = new TaskBudget(message.Budget.MaxCost ?? previous?.MaxCost,
                    message.Budget.MaxTurns ?? previous?.MaxTurns, message.Budget.MaxMinutes ?? previous?.MaxMinutes);
                Definition = JsonSerializer.Serialize(definition with { Budget = budget }, TaskWire.Json);
            }

            var now = clock.GetUtcNow();
            if (message.Note is { Length: > 0 } note)
            {
                journal.Append(this, now, TaskEvents.Message, TaskEvents.User, new MessageData(note));
            }

            return Queue(journal, now);
        }

        public BeginTask? Handle(SubmitTaskInput message, TaskJournal journal, TimeProvider clock)
        {
            var followUp = Status == TaskStatus.Succeeded && ReadState().Session is not null;
            if (ReadDefinition().Manual || (Status is not (TaskStatus.Running or TaskStatus.WaitingInput) && !followUp))
            {
                throw InvalidState("The task is not accepting input.");
            }

            var now = clock.GetUtcNow();
            LatestInput = message.Content;
            journal.Append(this, now, TaskEvents.Message, TaskEvents.User, new MessageData(message.Content, RequestId: message.RequestId));
            return Status == TaskStatus.WaitingInput || followUp ? Queue(journal, now) : null;
        }

        public async Task<BeginTask?> Handle(TaskApprovalDecided message, TaskJournal journal, TimeProvider clock,
            IAgentPermissionPolicies policies, CancellationToken ct)
        {
            var approval = message.Approval;
            if (message.TenantId != TenantId || Status != TaskStatus.WaitingApproval || approval.Id != ReadPendingApproval()?.Id)
            {
                return null;
            }

            var now = clock.GetUtcNow();
            PendingApproval = null;
            journal.Append(this, now, TaskEvents.Approval, TaskEvents.User,
                new ApprovalData(approval.Id, approval.Status, approval.Tool, approval.Risk, approval.DecidedBy), approval);
            var state = ReadState();
            if (state.Approvals.Remove(approval.Id, out var requestId))
            {
                // A real agent run: the agent stays alive, the decision is forwarded to it and it carries on (a rejection
                // is only a denied tool call, the agent adapts).
                var approved = approval.Status == ApprovalStates.Approved;
                state.Decisions.Add(new PermissionDecision(requestId, approved, approved ? null : "Rejected by the user."));
                WriteState(state);
                var offered = SuggestedPattern(approval);
                var codexCommand = approval.Input.TryGetProperty("tool", out var approvalTool)
                    && approvalTool.ValueKind == JsonValueKind.String && approvalTool.GetString() == PermissionEvaluator.CodexCommand;
                var rule = codexCommand ? offered : message.RulePattern ?? offered;
                if (approved && message.AlwaysAllow && rule is { Length: > 0 } pattern)
                {
                    await policies.AddRuleAsync(TenantId, ProjectId, pattern, PermissionActions.Allow, PermissionActions.ApprovalSource, ct);
                }

                return Queue(journal, now, ExecutionStage.Poll);
            }

            if (approval.Status == ApprovalStates.Approved)
            {
                ApprovedInput = approval.Input.GetRawText();
                return Queue(journal, now, ExecutionStage.WriteCall);
            }

            Summary = "The requested action was rejected.";
            Transition(journal, now, TaskStatus.Failed, Domain.StopReason.Error);
            return null;
        }

        /// <summary>Approve (optionally with the user's edited text) lets the same agent continue in agent mode; reject ends the task.</summary>
        public async Task<BeginTask?> Handle(DecideTaskPlan message, TaskJournal journal, TimeProvider clock, TaskJobControl control, CancellationToken ct)
        {
            if (Status != TaskStatus.WaitingPlanApproval)
            {
                throw InvalidState("The task has no plan waiting for approval.");
            }

            var state = ReadState();
            var now = clock.GetUtcNow();
            if (message.Decision == PlanDecisions.Reject)
            {
                await control.CancelAsync(this, ct);
                journal.Append(this, now, TaskEvents.Plan, TaskEvents.User,
                    new PlanData(PlanStates.Rejected, state.Plan ?? string.Empty, PlanText.Steps(state.Plan ?? string.Empty)));
                Summary = "The plan was rejected.";
                Transition(journal, now, TaskStatus.Cancelled, Domain.StopReason.Cancelled);
                return null;
            }

            var plan = message.Plan?.Trim() is { Length: > 0 } edited ? edited : state.Plan ?? string.Empty;
            state.Plan = plan;
            state.Mode = TaskModes.Agent;
            state.AttemptPrompt = $"The user approved this plan. Implement it now, following the steps in order.\n\n{plan}\n\nOriginal request:\n{ReadDefinition().Input}";
            WriteState(state);
            journal.Append(this, now, TaskEvents.Plan, TaskEvents.User, new PlanData(PlanStates.Approved, plan, PlanText.Steps(plan)));
            return Queue(journal, now);
        }

        public async Task Handle(SubmitManualTask message, ITaskBranches branches, TaskJournal journal, TimeProvider clock, TaskPluginHooks plugins, CancellationToken ct)
        {
            var definition = ReadDefinition();
            if (!definition.Manual || Status != TaskStatus.Running || ProjectId is null)
                throw InvalidState("The manual task is not active.");

            var result = await branches.SubmitAsync(new TaskSubmission(TenantId, ProjectId, Id,
                definition.Input, null, UserId, message.Author, UserId, Manual: true), ct);
            var state = ReadState();
            state.PullRequestId = result.PullRequestId;
            state.Review = result.PullRequestId is null ? null : ExecutionState.ReviewPending;
            WriteState(state);
            Transition(journal, clock.GetUtcNow(), TaskStatus.Succeeded, Domain.StopReason.Done);
            await plugins.FinishedAsync(this, ct);
        }

        public async Task Handle(ReviewTask message, TaskJournal journal, TimeProvider clock, TaskJobControl control, ITaskBranches branches, IMessageContext bus, CancellationToken ct)
        {
            var state = ReadState();
            if (Status != TaskStatus.Succeeded || state.Review != ExecutionState.ReviewPending)
            {
                throw InvalidState("There are no changes waiting for review.");
            }

            var now = clock.GetUtcNow();
            if (message.Decision == ReviewDecisions.Reject)
            {
                if (state.Branch is not null && ProjectId is not null)
                {
                    await branches.DiscardAsync(TenantId, ProjectId, Id, ct);
                }
                else
                {
                    await control.RevertAsync(this, ct);
                }
            }

            state.Review = message.Decision == ReviewDecisions.Reject ? ExecutionState.ReviewRejected : ExecutionState.ReviewAccepted;
            WriteState(state);
            if (ProjectId is { } project)
                await bus.PublishAsync(new TaskResourceOutcome(TenantId, project, Id, ReadDefinition().Input,
                    state.Review == ExecutionState.ReviewRejected ? ResourceOutcome.Rejected : ResourceOutcome.Accepted));

            journal.Append(this, now, TaskEvents.Message, TaskEvents.System,
                new MessageData(message.Decision == ReviewDecisions.Reject ? "Changes rejected: the files were restored." : "Changes accepted. Merge the pull request to apply them."));
        }

        private static string? SuggestedPattern(ApprovalSnapshot approval) =>
            approval.Input.ValueKind == JsonValueKind.Object && approval.Input.TryGetProperty("suggested_rule", out var rule)
            && rule.ValueKind == JsonValueKind.Object && rule.TryGetProperty("pattern", out var pattern) ? pattern.GetString() : null;

        private ApprovalSnapshot? ReadPendingApproval() =>
            PendingApproval is null ? null : JsonSerializer.Deserialize<ApprovalSnapshot>(PendingApproval, TaskWire.Json);

        private BeginTask Queue(TaskJournal journal, DateTimeOffset now, ExecutionStage stage = ExecutionStage.Plan)
        {
            Summary = null;
            Transition(journal, now, TaskStatus.Queued);
            return new BeginTask(Id, ++Attempt, stage);
        }

        private void SaveCheckpoint(TaskJournal journal, DateTimeOffset now, IPrefixedIdGenerator ids, string label)
        {
            CheckpointId = ids.Create("chk");
            journal.Append(this, now, TaskEvents.Checkpoint, TaskEvents.System, new CheckpointData(CheckpointId, label, HeadRef, 0));
        }

        private static ProblemException InvalidState(string detail) => Problems.Conflict("task_state_conflict", "Invalid task state", detail);
    }
}

internal sealed class TaskStep(IModelEngineFactory engines, IModelAccountAccess accounts, IAuthorizer auth,
    IEnumerable<ITaskExecutor> executors, IOptions<TaskExecutionOptions> options, ProjectTaskAdmission admission, TasksDbContext db)
{
    public TimeSpan Delay => options.Value.StepDelay;

    public Task<ExecutionResult> ExecuteAsync(TaskSaga task, ExecuteTaskStep message, DateTimeOffset now, TaskJobControl control, CancellationToken ct)
    {
        return admission.RunAsync(task.Id, async () =>
        {
            if (!await db.Tasks.AsNoTracking().AnyAsync(
                x => x.Id == task.Id && x.Attempt == message.Attempt && x.Status == TaskStatus.Running, ct))
            {
                return new ExecutionResult(ExecutionOutcome.Superseded);
            }

            ExecutionResult result;
            try
            {
                result = await ExecuteCoreAsync(task, message, now, ct);
            }
            catch (ProblemException problem)
            {
                result = new ExecutionResult(ExecutionOutcome.Failed, problem.Detail ?? problem.Title);
            }

            if (result.Outcome == ExecutionOutcome.Failed)
            {
                await control.CancelAsync(task, ct);
            }

            return result;
        }, ct);
    }

    private async Task<ExecutionResult> ExecuteCoreAsync(TaskSaga task, ExecuteTaskStep message, DateTimeOffset now, CancellationToken ct)
    {
        var definition = task.ReadDefinition();
        var subject = Subject.ForUser(task.TenantId, task.UserId);
        if (!await auth.CanAsync(subject, TaskPermissions.Create, null, ct)
            || !await auth.CanAsync(subject, AgentPermissions.Use, new ResourceRef(AgentPermissions.Resource, task.AgentId), ct)
            || (!options.Value.UseFakeExecutor && task.ProjectId is { } projectId
                && !await auth.CanAsync(subject, ProjectPermissions.Update, new ResourceRef(ProjectPermissions.Resource, projectId), ct)
                && !await TaskAccess.CanRunProjectAsync(auth, subject, new ResourceRef(ProjectPermissions.Resource, projectId), ct))
            || (definition.Engine.AccountId is { } accountId
                && !await accounts.CanUseAsync(subject, accountId, definition.Engine.Provider!, ct)))
        {
            return new ExecutionResult(ExecutionOutcome.Failed, "The initiating user's execution permission changed.");
        }

        var engine = engines.Resolve(definition.Engine.Provider, definition.Engine.Kind);
        var executor = executors.SingleOrDefault();
        return executor is null || engine is null
            ? new ExecutionResult(ExecutionOutcome.Failed, "No executor is available for this engine.")
            : await executor.RunAsync(new TaskExecution(task, definition, message.Stage, now, message.PreviousStepAt), ct);
    }
}

internal static class ReviewDecisions
{
    public const string Accept = "accept";
    public const string Reject = "reject";
}
