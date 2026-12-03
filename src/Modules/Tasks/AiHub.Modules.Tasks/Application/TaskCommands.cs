using AiHub.Modules.Resources.Contracts;
using System.Globalization;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Tasks.Infrastructure;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using TaskStatus = AiHub.Modules.Tasks.Domain.TaskStatus;

namespace AiHub.Modules.Tasks.Application;

internal sealed record CreateTaskRequest(string? AgentId, string? Input, string? ProjectId, TaskEngine? Engine,
    TaskBudget? Budget, string? WebhookUrl, string? Mode = null, string[]? ResourceIds = null);

internal sealed record ResumeTaskRequest(string? FromCheckpoint, TaskBudget? Budget, string? Note);
internal sealed record TaskInputRequest(string? Content);
internal sealed record TaskReviewRequest(string? Decision);
internal sealed record TaskPlanRequest(string? Decision, string? Plan);

internal sealed class TaskPlanValidator : AbstractValidator<TaskPlanRequest>
{
    public TaskPlanValidator()
    {
        RuleFor(x => x.Decision).Must(value => value is PlanDecisions.Approve or PlanDecisions.Reject);
        RuleFor(x => x.Plan).MaximumLength(20_000);
    }
}

internal sealed class TaskReviewValidator : AbstractValidator<TaskReviewRequest>
{
    public TaskReviewValidator() => RuleFor(x => x.Decision).Must(value => value is ReviewDecisions.Accept or ReviewDecisions.Reject);
}

internal sealed class CreateTaskValidator : AbstractValidator<CreateTaskRequest>
{
    public CreateTaskValidator(IModelEngineFactory engines)
    {
        RuleFor(x => x.AgentId).NotEmpty();
        RuleFor(x => x.Input).NotEmpty();
        RuleFor(x => x.ProjectId).Must(id => id is null || !string.IsNullOrWhiteSpace(id));
        RuleFor(x => x.WebhookUrl).Must(value => value is null || Uri.TryCreate(value, UriKind.Absolute, out _));
        When(x => x.Engine is not null, () =>
        {
            RuleFor(x => x.Engine!.Kind).NotEmpty();
            RuleFor(x => x.Engine!.Provider)
                .Must((request, provider) => engines.Resolve(provider, request.Engine!.Kind) is not null)
                .WithMessage("Choose a supported engine and provider.");
            RuleFor(x => x.Engine!.Model).NotEmpty();
            RuleFor(x => x.Engine!.Effort).Must(effort => effort is null or "low" or "medium" or "high" or "xhigh" or "max");
            RuleFor(x => x.Engine!.AccountId).Must(id => id is null || !string.IsNullOrWhiteSpace(id));
        });
        RuleFor(x => x.Budget).Must(TaskBudgetValidation.IsValid);
        RuleFor(x => x.Mode).Must(mode => mode is null or "agent" or "plan" or "ask");
    }
}

internal sealed class TaskInputValidator : AbstractValidator<TaskInputRequest>
{
    public TaskInputValidator() => RuleFor(x => x.Content).NotEmpty();
}

internal static class TaskBudgetValidation
{
    public static bool IsValid(TaskBudget? budget) => budget is null
        || (budget.MaxTurns is null or >= 0 && budget.MaxMinutes is null or >= 0
            && (budget.MaxCost is null || decimal.TryParse(budget.MaxCost,
                NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)));
}

internal sealed class TaskCommands(TaskAccess access, IAgentVersionQuery agents, IModelEngineFactory engines,
    IModelAccountAccess accounts, IEnumerable<ITaskExecutor> executors, IPrefixedIdGenerator ids,
    IDbContextOutbox<TasksDbContext> outbox, TaskJournal journal, IMessageBus bus, TimeProvider clock,
    ProjectTaskAdmission admission, IAuthorizer authorizer, IProjectDirectory projects, ITaskResources resources)
{
    public async Task<TaskView> CreateAsync(CreateTaskRequest request, CancellationToken ct, string? requestId = null) =>
        await CreateAsync(await access.CallerAsync(ct), request, ct, requestId: requestId);

    /// <summary>Creates a task for <paramref name="caller"/>; also used when no HTTP request exists (scheduled work items).</summary>
    public async Task<TaskView> CreateAsync(Subject caller, CreateTaskRequest request, CancellationToken ct, string? taskId = null, string? requestId = null)
    {
        var version = await agents.CurrentAsync(caller, request.AgentId!, ct) ?? throw Problems.NotFound("Agent not found");
        if (!executors.Any())
        {
            throw new ProblemException(StatusCodes.Status503ServiceUnavailable, "task_executor_unavailable", "No task executor is configured.");
        }

        var engine = request.Engine ?? version.Definition.GetProperty("engine").Deserialize<TaskEngine>(TaskWire.Json)!;
        if (engines.Resolve(engine.Provider, engine.Kind) is null)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["engine"] = ["Choose a supported engine."] });
        }

        if (engine.AccountId is { } accountId && !await accounts.CanUseAsync(caller, accountId, engine.Provider!, ct))
        {
            throw Problems.Forbidden("Forbidden", "You cannot use this model account.");
        }

        var defaults = version.Definition.TryGetProperty("budget", out var storedBudget)
            ? storedBudget.Deserialize<TaskBudget>(TaskWire.Json)
            : null;
        var budget = request.Budget is { } requested
            ? new TaskBudget(requested.MaxCost ?? defaults?.MaxCost, requested.MaxTurns ?? defaults?.MaxTurns,
                requested.MaxMinutes ?? defaults?.MaxMinutes)
            : defaults;
        ResourceSelection[]? selections = null;
        if (request.ResourceIds is { Length: > 0 } selected)
        {
            if (request.ProjectId is not { Length: > 0 } resourceProject)
                throw Problems.BadRequest("resource_project_required", "Select a project to attach resources");
            selections = await resources.ResolveSelectionsAsync(caller.TenantId, resourceProject, caller.Id, selected, ct);
        }

        var definition = new TaskDefinition(engine, budget, version.Definition, request.Input!, request.WebhookUrl, request.Mode,
            Resources: selections);
        var now = clock.GetUtcNow();
        var task = new TaskSaga
        {
            Id = taskId ?? ids.Create(TaskWorktreeId.TaskIdPrefix),
            TenantId = caller.TenantId,
            UserId = caller.Id,
            AgentId = request.AgentId!,
            AgentVersion = version.Number,
            ProjectId = request.ProjectId,
            CreatedAt = now,
            Definition = JsonSerializer.Serialize(definition, TaskWire.Json),
        };

        var project = executors.Any(x => x is RealTaskExecutor) ? task.ProjectId : null;
        if (project is not null)
            await RequireProjectWriteAsync(caller, project, ct, agentTask: true);

        return await admission.RunAsync(task.Id, async () =>
        {
            outbox.DbContext.Tasks.Add(task);
            journal.Append(task, now, TaskEvents.Message, TaskEvents.User, new MessageData(definition.Input, RequestId: requestId));
            task.Transition(journal, now, TaskStatus.Queued);
            await outbox.PublishAsync(new BeginTask(task.Id, task.Attempt));
            await outbox.SaveChangesAndFlushMessagesAsync(ct);
            return task.ToView();
        }, ct);
    }

    public async Task<TaskView> CreateManualAsync(string? projectId, string? title, ITaskBranches branches, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(projectId) || string.IsNullOrWhiteSpace(title) || title.Length > 200)
            throw Problems.Validation(new Dictionary<string, string[]> { ["title"] = ["Choose a project and a title of at most 200 characters."] });
        var caller = await access.CallerAsync(ct);
        await RequireProjectWriteAsync(caller, projectId, ct);
        var now = clock.GetUtcNow();
        var task = new TaskSaga
        {
            Id = ids.Create(TaskWorktreeId.TaskIdPrefix), TenantId = caller.TenantId, UserId = caller.Id, AgentId = string.Empty, AgentVersion = 0,
            ProjectId = projectId, CreatedAt = now, StartedAt = now,
            Definition = JsonSerializer.Serialize(new TaskDefinition(new TaskEngine(null, null, null, null, null),
                null, JsonSerializer.SerializeToElement(new { }), title.Trim(), null, Manual: true), TaskWire.Json),
        };
        var workspace = await branches.BeginAsync(caller.TenantId, projectId, task.Id, ct);
        task.WriteState(new ExecutionState { Branch = workspace.Branch, WorktreeId = workspace.WorktreeId });
        outbox.DbContext.Tasks.Add(task);
        task.Transition(journal, now, TaskStatus.Running);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        return task.ToView();
    }

    public async Task<TaskView> SubmitManualAsync(string id, string author, CancellationToken ct)
    {
        var caller = await access.CallerAsync(ct);
        var task = await access.GetAsync(caller, id, ct);
        if (task.ProjectId is null)
            throw Problems.Forbidden("Forbidden", "Only a project task can be submitted.");
        await RequireProjectWriteAsync(caller, task.ProjectId, ct);
        return await ChangeAsync(id, new SubmitManualTask(id, author), ct);
    }

    private async Task RequireProjectWriteAsync(Subject caller, string project, CancellationToken ct, bool agentTask = false)
    {
        var resource = new ResourceRef(ProjectPermissions.Resource, project);
        var canEdit = await authorizer.CanAsync(caller, ProjectPermissions.Update, resource, ct);
        if (!canEdit && (!agentTask || !await TaskAccess.CanRunProjectAsync(authorizer, caller, resource, ct)))
            throw Problems.Forbidden("Forbidden", "You cannot edit this project.");
        if (await projects.GetAsync(caller.TenantId, project, ct) is not { Ready: true })
            throw Problems.Conflict("project_not_ready", "The project's code is not ready yet");
    }

    public async Task<TaskView> ChangeAsync(string id, object command, CancellationToken ct)
    {
        var caller = await access.CallerAsync(ct);
        var task = await access.GetAsync(caller, id, ct);
        return await admission.RunAsync(task.Id, async () =>
        {
            await bus.InvokeAsync(command, ct);
            return (await access.GetAsync(id, ct)).ToView();
        }, ct);
    }
}
