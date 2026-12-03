using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.WorkItems.Contracts;
using AiHub.Modules.WorkItems.Domain;
using AiHub.Modules.WorkItems.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.WorkItems.Features;

internal sealed class WorkItemEndpoints : IEndpoint
{
    private const string ItemRoute = Routes.WorkItems + "/{" + Routes.WorkItemId + "}";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Routes.WorkItems, async (HttpRequest request, WorkItemScope scope, WorkItemService service, CancellationToken ct) =>
                TypedResults.Ok(await service.ListAsync(await scope.CallerAsync(ct), ReadFilter(request.Query),
                    PageRequest.Create(request.Query["cursor"], int.TryParse(request.Query["limit"], out var limit) ? limit : null), ct)))
            .RequirePermission(WorkItemPermissions.Read).WithName("getWorkItems");

        routes.MapPost(Routes.WorkItems, async (JsonElement? body, WorkItemScope scope, WorkItemService service, CancellationToken ct) =>
                TypedResults.Created((string?)null, await service.CreateAsync(await scope.CallerAsync(ct), Validation.Required(body), ct)))
            .RequirePermission(WorkItemPermissions.Write).WithTenantIdempotency().WithName("postWorkItems");

        routes.MapGet(ItemRoute, async ([FromRoute(Name = Routes.WorkItemId)] string id, WorkItemScope scope, WorkItemService service, CancellationToken ct) =>
                TypedResults.Ok(await service.GetAsync(await scope.CallerAsync(ct), id, ct)))
            .RequirePermission(WorkItemPermissions.Read).WithName("getWorkItemsById");

        routes.MapPatch(ItemRoute, async ([FromRoute(Name = Routes.WorkItemId)] string id, JsonElement? body, WorkItemScope scope,
                WorkItemService service, CancellationToken ct) =>
                TypedResults.Ok(await service.PatchAsync(await scope.CallerAsync(ct), id, Validation.Required(body), ct)))
            .RequirePermission(WorkItemPermissions.Write).WithName("patchWorkItems");

        routes.MapDelete(ItemRoute, async ([FromRoute(Name = Routes.WorkItemId)] string id, WorkItemScope scope, WorkItemService service, CancellationToken ct) =>
            {
                await service.DeleteAsync(await scope.CallerAsync(ct), id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(WorkItemPermissions.Write).WithName("deleteWorkItems");

        routes.MapGet(ItemRoute + "/comments", async ([FromRoute(Name = Routes.WorkItemId)] string id, string? cursor, int? limit,
                WorkItemScope scope, WorkItemsDbContext db, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                await EnsureExistsAsync(db, caller, id, ct);
                var page = PageRequest.Create(cursor, limit);
                var query = db.Comments.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.WorkItemId == id);
                if (page.After is { } after)
                {
                    query = query.Where(x => string.Compare(x.Id, after) > 0);
                }

                var rows = await query.OrderBy(x => x.Id).Take(page.FetchSize).ToListAsync(ct);
                return TypedResults.Ok(CursorPage.From(rows.Select(CommentDto.From).ToList(), page.Limit, x => x.Id));
            })
            .RequirePermission(WorkItemPermissions.Read).WithName("getWorkItemsComments");

        routes.MapPost(ItemRoute + "/comments", async ([FromRoute(Name = Routes.WorkItemId)] string id, JsonElement? body, WorkItemScope scope,
                IDbContextOutbox<WorkItemsDbContext> outbox, IPrefixedIdGenerator ids, TimeProvider clock, WorkItemService service, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var errors = new Dictionary<string, string[]>();
                var text = new Body(Validation.Required(body), errors).String("body")?.Trim();
                if (string.IsNullOrEmpty(text))
                {
                    errors["body"] = ["Comment text is required."];
                }

                Validation.ThrowIf(errors);
                var item = await outbox.DbContext.WorkItems.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id, ct)
                    ?? throw Problems.NotFound("Work item not found");
                var row = new CommentRow
                {
                    Id = ids.Create(IdPrefixes.Comment), TenantId = caller.TenantId, WorkItemId = id, AuthorType = Assignees.User, AuthorId = caller.Id,
                    Body = text!, CreatedAt = clock.GetUtcNow(),
                };
                outbox.DbContext.Comments.Add(row);
                service.Record(item, caller.Id, "commented", new { comment_id = row.Id });
                await outbox.SaveChangesAndFlushMessagesAsync(ct);
                return TypedResults.Created((string?)null, CommentDto.From(row));
            })
            .RequirePermission(WorkItemPermissions.Write).WithTenantIdempotency().WithName("postWorkItemsComments");

        // Not in the OpenAPI contract: the activity log of an item.
        routes.MapGet(ItemRoute + "/activity", async ([FromRoute(Name = Routes.WorkItemId)] string id, string? cursor, int? limit,
                WorkItemScope scope, WorkItemsDbContext db, ITaskOwnership tasks, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                await EnsureExistsAsync(db, caller, id, ct);
                var page = PageRequest.Create(cursor, limit);
                var query = db.Activity.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.WorkItemId == id);
                if (page.After is { } after)
                {
                    query = query.Where(x => string.Compare(x.Id, after) < 0);
                }

                var rows = await query.OrderByDescending(x => x.Id).Take(page.FetchSize).ToListAsync(ct);
                var activity = rows.Select(x => new ActivityDto(x.Id, x.Kind, new AssigneeDto(x.ActorType, x.ActorId),
                    JsonSerializer.Deserialize<JsonElement>(x.Data), x.At)).ToList();
                var taskIds = activity.Select(x => TaskLink(x.Data)).OfType<string>().Distinct().ToArray();
                var owned = (await tasks.OwnedIdsAsync(caller, taskIds, ct)).ToHashSet(StringComparer.Ordinal);
                return TypedResults.Ok(CursorPage.From(activity.Select(x => TaskLink(x.Data) is { } taskId && !owned.Contains(taskId)
                    ? x with { Actor = x.Actor.Id == taskId ? new AssigneeDto(x.Actor.Type, "system") : x.Actor,
                        Data = JsonSerializer.SerializeToElement(x.Data.EnumerateObject()
                            .Where(p => p.Name is not ("task_id" or "task")).ToDictionary(p => p.Name, p => p.Value)) }
                    : x).ToList(), page.Limit, x => x.Id));
            })
            .RequirePermission(WorkItemPermissions.Read).WithName("getWorkItemsActivity");

        routes.MapPost(ItemRoute + "/assign-agent", async ([FromRoute(Name = Routes.WorkItemId)] string id, JsonElement? body, WorkItemScope scope,
                IDbContextOutbox<WorkItemsDbContext> outbox, StatusStore statuses, ITaskLauncher launcher, WorkItemService service,
                CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var json = Validation.Required(body);
                var errors = new Dictionary<string, string[]>();
                var reader = new Body(json, errors);
                var agentId = reader.String("agent_id");
                if (string.IsNullOrWhiteSpace(agentId))
                {
                    errors["agent_id"] = ["An agent is required."];
                }

                Validation.ThrowIf(errors);
                var item = await outbox.DbContext.WorkItems.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id, ct)
                    ?? throw Problems.NotFound("Work item not found");
                var input = reader.String("input") ?? (string.IsNullOrWhiteSpace(item.Description) ? item.Title : item.Title + "\n\n" + item.Description);
                var task = await launcher.LaunchAsync(caller, new TaskLaunch(agentId!, input, item.ProjectId, ReadEngine(json), ReadBudget(json), ResourceIds: item.ResourceIds), ct);
                var book = await statuses.LoadAsync(caller.TenantId, ct);
                (item.AssigneeType, item.AssigneeId, item.TaskId, item.PullRequestId) = (Assignees.Agent, agentId, task.Id, null);
                service.MoveTo(item, book.ByKey(StatusKeys.InProgress));
                service.Record(item, caller.Id, "assigned_agent", new { agent_id = agentId, task_id = task.Id });
                await outbox.SaveChangesAndFlushMessagesAsync(ct);
                var dto = await service.GetAsync(caller, id, ct);
                return TypedResults.Accepted((string?)null, new { work_item = dto, task });
            })
            .RequirePermission(WorkItemPermissions.AssignAgent).WithTenantIdempotency().WithName("postWorkItemsAssignAgent");
    }

    private static string? TaskLink(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object && (data.TryGetProperty("task_id", out var task) || data.TryGetProperty("task", out task))
            && task.ValueKind == JsonValueKind.String ? task.GetString() : null;

    private static async Task EnsureExistsAsync(WorkItemsDbContext db, Subject caller, string id, CancellationToken ct)
    {
        if (!await db.WorkItems.AnyAsync(x => x.TenantId == caller.TenantId && x.Id == id, ct))
        {
            throw Problems.NotFound("Work item not found");
        }
    }

    private static WorkItemFilter ReadFilter(IQueryCollection query)
    {
        string? Text(string name) => string.IsNullOrWhiteSpace(query[name]) ? null : query[name].ToString();
        var errors = new Dictionary<string, string[]>();
        DateOnly? Date(string name)
        {
            if (Text(name) is not { } text)
            {
                return null;
            }

            if (DateOnly.TryParseExact(text, "yyyy-MM-dd", out var value))
            {
                return value;
            }

            errors[name] = ["Must be a date (yyyy-MM-dd)."];
            return null;
        }

        var category = Text("status_category");
        if (category is not null && !StatusCategories.IsValid(category))
        {
            errors["status_category"] = ["Unknown status category."];
        }

        var filter = new WorkItemFilter(Text("project_id"), Text("sprint_id"), Text("space_id"), Text("status_id"), category, Text("status"),
            Text("assignee"), Text("parent_id"), Text("label"), Date("due_from"), Date("due_to"), Text("q"));
        Validation.ThrowIf(errors);
        return filter;
    }

    private static TaskLaunchEngine? ReadEngine(JsonElement json) =>
        json.TryGetProperty("engine", out var engine) && engine.ValueKind == JsonValueKind.Object
            ? new TaskLaunchEngine(Str(engine, "kind"), Str(engine, "provider"), Str(engine, "model"), Str(engine, "effort"), Str(engine, "account_id")) : null;

    private static TaskLaunchBudget? ReadBudget(JsonElement json) =>
        json.TryGetProperty("budget", out var budget) && budget.ValueKind == JsonValueKind.Object
            ? new TaskLaunchBudget(Str(budget, "max_cost"), Long(budget, "max_turns"), Long(budget, "max_minutes")) : null;

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static long? Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}

internal sealed record CommentDto(string Id, string WorkItemId, AssigneeDto Author, string Body, IReadOnlyList<object> Attachments, DateTimeOffset CreatedAt)
{
    public static CommentDto From(CommentRow row) => new(row.Id, row.WorkItemId, new AssigneeDto(row.AuthorType, row.AuthorId), row.Body, [], row.CreatedAt);
}

internal sealed record ActivityDto(string Id, string Kind, AssigneeDto Actor, JsonElement Data, DateTimeOffset At);
