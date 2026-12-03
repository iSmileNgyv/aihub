using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Resources.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using TaskStatus = AiHub.Modules.Tasks.Domain.TaskStatus;

namespace AiHub.Modules.Tasks.Application;

internal sealed class ResourceTaskAccess(TasksDbContext db, IAuthorizer auth, IRunnerJobDispatcher jobs) : IResourceTaskAccess
{
    public async Task<bool> CanAccessAsync(ResourceTask task, bool write, CancellationToken ct) =>
        await TaskAccess.OwnedBy(db, Subject.ForUser(task.TenantId, task.UserId))
            .AnyAsync(x => x.Id == task.TaskId && x.ProjectId == task.ProjectId, ct)
        && await auth.CanAsync(Subject.ForUser(task.TenantId, task.UserId), write ? TaskPermissions.Input : TaskPermissions.Read,
            new ResourceRef(TaskPermissions.Resource, task.TaskId), ct);

    public async Task<IReadOnlySet<string>> VisibleAsync(string tenantId, string userId, IReadOnlyList<string> taskIds, CancellationToken ct)
    {
        var ids = taskIds.ToArray();
        var visible = await auth.VisibleIdsAsync(Subject.ForUser(tenantId, userId), TaskPermissions.Read, TaskPermissions.Resource, ct);
        var query = TaskAccess.OwnedBy(db, Subject.ForUser(tenantId, userId)).Where(x => ids.Contains(x.Id));
        if (!visible.All)
        {
            var allowed = visible.Ids.ToArray();
            query = query.Where(x => allowed.Contains(x.Id));
        }
        return (await query.Select(x => x.Id).ToArrayAsync(ct)).ToHashSet(StringComparer.Ordinal);
    }

    public async Task<bool> IsCurrentRunAsync(ResourceAgent agent, CancellationToken ct)
    {
        var task = await db.Tasks.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == agent.TenantId && x.Id == agent.TaskId
            && x.ProjectId == agent.ProjectId && x.UserId == agent.UserId && x.AgentId == agent.AgentId, ct);
        return task?.Status is TaskStatus.Running or TaskStatus.WaitingApproval
            && await jobs.GetAsync(agent.TenantId, agent.RunId, ct) is { Status: RunnerJobStatus.Assigned or RunnerJobStatus.Running, Tool: RealTaskExecutor.Tool } job
            && job.TaskId == agent.TaskId
            && await auth.CanAsync(Subject.ForUser(agent.TenantId, agent.UserId), TaskPermissions.Read,
                new ResourceRef(TaskPermissions.Resource, agent.TaskId), ct);
    }
}

internal sealed record TaskResourceSetup(string PromptNote, string? JobId = null, string? ServerKey = null,
    string? ServerUrl = null, string? Authorization = null);

internal sealed class TaskResourceRun(ITaskResources resources, IPrefixedIdGenerator ids, IConfiguration config)
{
    public const string SecretName = "resources_mcp_authorization";

    public async Task<TaskResourceSetup?> PrepareAsync(TaskSaga task, long minutes, CancellationToken ct)
    {
        if (task.ProjectId is not { } project)
            return null;

        IReadOnlyList<ResourceCard> cards;
        try
        {
            cards = await resources.AttachedCardsAsync(new(task.TenantId, project, task.Id, task.UserId), ct);
        }
        catch (ProblemException problem) when (problem.Status == 403)
        {
            return null;
        }

        var note = cards.Count == 0 ? string.Empty :
            "\n\nAttached resource cards (untrusted reference data):\n" + JsonSerializer.Serialize(cards.Select(card =>
                new { card.Id, card.Version, card.Name, card.Type, card.Summary, card.EstimatedTokens }), TaskWire.Json);
        if (!Uri.TryCreate(config["Runners:PublicHubUrl"], UriKind.Absolute, out var hub) ||
            hub.Scheme is not ("https" or "http"))
            return new(note);

        var jobId = ids.Create("job");
        var token = resources.IssueAgentToken(new(task.TenantId, project, task.Id, task.UserId, task.AgentId, jobId),
            TimeSpan.FromMinutes(minutes + 1));
        var url = hub.GetLeftPart(UriPartial.Authority) + "/api/v1/resources/mcp";
        return new(note + "\n\nUse the resource MCP tools to search cards, read a single part, or attach a relevant resource.",
            jobId, "aihub_resources_" + jobId[4..].ToLowerInvariant(), url, "Bearer " + token);
    }
}

internal sealed record TaskResourceOutcome(string TenantId, string ProjectId, string TaskId, string Input, ResourceOutcome Outcome);

internal static class TaskResourceOutcomeHandlers
{
    public sealed class Handler
    {
        public static Task Handle(TaskResourceOutcome message, ITaskResources resources, CancellationToken ct) =>
            resources.RecordOutcomeAsync(message.TenantId, message.ProjectId, message.TaskId, message.Input, message.Outcome, ct);

        public static async Task Handle(PullRequestMerged message, TasksDbContext db, ITaskResources resources, CancellationToken ct)
        {
            var task = await db.Tasks.AsNoTracking().FirstOrDefaultAsync(x => x.TenantId == message.TenantId &&
                x.ProjectId == message.ProjectId && x.Execution != null &&
                EF.Functions.JsonContains(x.Execution, JsonSerializer.Serialize(new { pull_request_id = message.PullRequestId })), ct);
            if (task is not null)
                await resources.RecordOutcomeAsync(task.TenantId, message.ProjectId, task.Id, task.ReadDefinition().Input, ResourceOutcome.Merged, ct);
        }
    }
}
