using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Repos.Contracts;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.BuildingBlocks.Http;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using TaskStatus = AiHub.Modules.Tasks.Domain.TaskStatus;

namespace AiHub.Modules.Tasks.Api.Features.Tasks;

internal sealed class TaskEndpoints : IEndpoint
{
    private static string? RequestId(HttpRequest request) =>
        request.Headers.TryGetValue(HeaderNames.IdempotencyKey, out var key) && !string.IsNullOrWhiteSpace(key.ToString())
            ? key.ToString().Trim() : null;

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(TaskRoutes.Collection, ListAsync).RequireAuthenticatedOnly().WithName("getTasks");

        routes.MapPost(TaskRoutes.Collection, async (CreateTaskRequest request, HttpRequest http, TaskCommands commands, CancellationToken ct) =>
            {
                var task = await commands.CreateAsync(request, ct, RequestId(http));
                return TypedResults.Accepted(value: task, uri: ApiRoutes.V1 + TaskRoutes.Collection + "/" + task.Id);
            })
            .RequirePermission(TaskPermissions.Create)
            .WithTenantIdempotency().WithValidation<CreateTaskRequest>().WithName("postTasks");

        routes.MapPost(TaskRoutes.Collection + "/manual", async (ManualTaskInput input, TaskCommands commands,
                ITaskBranches branches, CancellationToken ct) =>
                TypedResults.Created((string?)null, await commands.CreateManualAsync(input.ProjectId, input.Title, branches, ct)))
            .RequirePermission(TaskPermissions.Create).WithTenantIdempotency().WithName("postTasksManual");

        routes.MapPost(TaskRoutes.Item + "/submit", async ([FromRoute(Name = TaskRoutes.Id)] string id,
                TaskCommands commands, ICurrentUser user, CancellationToken ct) =>
                TypedResults.Ok(await commands.SubmitManualAsync(id, user.Name ?? user.UserId, ct)))
            .RequireTaskPermission(TaskPermissions.Input).WithName("postTasksSubmit");

        routes.MapGet(TaskRoutes.Item, async ([FromRoute(Name = TaskRoutes.Id)] string id, TaskAccess access, CancellationToken ct) =>
            {
                var caller = await access.CallerAsync(ct);
                var task = await access.GetAsync(caller, id, ct);
                return TypedResults.Ok(task.ToView(includePrompt: true));
            })
            .RequireTaskPermission(TaskPermissions.Read).WithName("getTasksById");

        routes.MapPost(TaskRoutes.Item + "/input", async ([FromRoute(Name = TaskRoutes.Id)] string id, TaskInputRequest request,
                HttpRequest http, TaskCommands commands, CancellationToken ct) =>
            {
                await commands.ChangeAsync(id, new SubmitTaskInput(id, request.Content!, RequestId(http)), ct);
                return TypedResults.Accepted((string?)null);
            })
            .RequireTaskPermission(TaskPermissions.Input)
            .WithTenantIdempotency(http => new ResourceRef(TaskPermissions.Resource, (string)http.GetRouteValue(TaskRoutes.Id)!))
            .WithValidation<TaskInputRequest>().WithName("postTasksInput");

        // Not in the OpenAPI contract: accept or reject the files an agent changed (reject restores them).
        routes.MapPost(TaskRoutes.Item + "/review", async ([FromRoute(Name = TaskRoutes.Id)] string id, TaskReviewRequest request,
                TaskCommands commands, CancellationToken ct) =>
                TypedResults.Ok(await commands.ChangeAsync(id, new ReviewTask(id, request.Decision!), ct)))
            .RequireTaskPermission(TaskPermissions.Input)
            .WithValidation<TaskReviewRequest>().WithName("postTasksReview");

        routes.MapPost(TaskRoutes.Item + "/plan", async ([FromRoute(Name = TaskRoutes.Id)] string id, TaskPlanRequest request,
                TaskCommands commands, CancellationToken ct) =>
                TypedResults.Accepted((string?)null, await commands.ChangeAsync(id, new DecideTaskPlan(id, request.Decision!, request.Plan), ct)))
            .RequireTaskPermission(TaskPermissions.Input)
            .WithValidation<TaskPlanRequest>().WithName("postTasksPlan");

        routes.MapPost(TaskRoutes.Item + "/cancel", async ([FromRoute(Name = TaskRoutes.Id)] string id, TaskCommands commands,
                CancellationToken ct) => TypedResults.Accepted((string?)null, await commands.ChangeAsync(id, new CancelTask(id), ct)))
            .RequireTaskPermission(TaskPermissions.Cancel).WithName("postTasksCancel");

        routes.MapPost(TaskRoutes.Item + "/resume", async ([FromRoute(Name = TaskRoutes.Id)] string id, ResumeTaskRequest? request,
                TaskCommands commands, CancellationToken ct) =>
            {
                if (!TaskBudgetValidation.IsValid(request?.Budget))
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["budget"] = ["Use nonnegative budget limits."] });
                }

                return TypedResults.Accepted((string?)null,
                    await commands.ChangeAsync(id, new ResumeTask(id, request?.FromCheckpoint, request?.Budget, request?.Note), ct));
            })
            .RequireTaskPermission(TaskPermissions.Resume).WithName("postTasksResume");
    }

    private static async Task<IResult> ListAsync(string? cursor, int? limit, string? status, bool? active,
        [FromQuery(Name = "project_id")] string? projectId, TaskAccess access, IAuthorizer authorizer, TasksDbContext db, CancellationToken ct)
    {
        var caller = await access.CallerAsync(ct);
        var visible = await authorizer.VisibleIdsAsync(caller, TaskPermissions.Read, TaskPermissions.Resource, ct);
        if (!visible.All && visible.Ids.Count == 0)
            throw Problems.Forbidden("Forbidden", "You cannot read tasks.");
        var page = PageRequest.Create(cursor, limit);
        var after = page.After ?? string.Empty;
        var query = TaskAccess.OwnedBy(db, caller).Where(row => string.Compare(row.Id, after) > 0);
        if (!visible.All)
        {
            var allowed = visible.Ids.ToArray();
            query = query.Where(row => allowed.Contains(row.Id));
        }

        if (status is not null)
        {
            var selected = Enum.GetValues<TaskStatus>()
                .Where(candidate => System.Text.Json.JsonNamingPolicy.SnakeCaseLower.ConvertName(candidate.ToString()) == status)
                .Select(candidate => (TaskStatus?)candidate).SingleOrDefault()
                ?? throw Problems.Validation(new Dictionary<string, string[]> { ["status"] = ["Choose a valid task status."] });
            query = query.Where(row => row.Status == selected);
        }

        if (active == true)
        {
            query = query.Where(row => row.Status == TaskStatus.Queued || row.Status == TaskStatus.Running ||
                row.Status == TaskStatus.WaitingApproval || row.Status == TaskStatus.WaitingInput ||
                row.Status == TaskStatus.WaitingPlanApproval || row.Status == TaskStatus.Paused ||
                (row.Status == TaskStatus.Succeeded && row.Execution != null && EF.Functions.JsonContains(row.Execution, "{\"review\":\"pending\"}")));
        }

        if (projectId is not null)
        {
            query = query.Where(row => row.ProjectId == projectId);
        }

        var rows = await query.OrderBy(row => row.Id).Take(page.FetchSize).ToListAsync(ct);
        return TypedResults.Ok(CursorPage.From(rows.Select(row => row.ToView()).ToList(), page.Limit, row => row.Id));
    }
}

internal sealed record ManualTaskInput(string? ProjectId, string? Title);
