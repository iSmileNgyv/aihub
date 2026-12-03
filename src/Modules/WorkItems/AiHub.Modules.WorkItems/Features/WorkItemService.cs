using System.Text.Json;
using AiHub.Modules.Resources.Contracts;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.WorkItems.Domain;
using AiHub.Modules.WorkItems.Persistence;
using AiHub.Modules.WorkItems.Scheduling;
using Microsoft.EntityFrameworkCore;
using Wolverine;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.WorkItems.Features;

internal sealed record WorkItemFilter(string? ProjectId, string? SprintId, string? SpaceId, string? StatusId, string? StatusCategory,
    string? Status, string? Assignee, string? ParentId, string? Label, DateOnly? DueFrom, DateOnly? DueTo, string? Query);

internal sealed class WorkItemService(IDbContextOutbox<WorkItemsDbContext> outbox, StatusStore statuses, IPrefixedIdGenerator ids,
    TimeProvider clock, IAgentVersionQuery agents, ITaskResources resources, ITaskOwnership tasks)
{
    private const string KeyPrefix = "AH-";
    private const char CursorSeparator = '|';
    private static readonly string[] Priorities = ["none", "low", "medium", "high", "urgent"];

    private WorkItemsDbContext Db => outbox.DbContext;

    public async Task<CursorPage<WorkItemDto>> ListAsync(Subject caller, WorkItemFilter filter, PageRequest page, CancellationToken ct)
    {
        var book = await statuses.LoadAsync(caller.TenantId, ct);
        var query = Db.WorkItems.AsNoTracking().Where(x => x.TenantId == caller.TenantId);
        if (filter.ProjectId is not null)
        {
            query = query.Where(x => x.ProjectId == filter.ProjectId);
        }

        if (filter.SprintId is not null)
        {
            query = query.Where(x => x.SprintId == filter.SprintId);
        }

        if (filter.SpaceId is not null)
        {
            query = query.Where(x => x.SpaceId == filter.SpaceId);
        }

        if (filter.ParentId is not null)
        {
            query = query.Where(x => x.ParentId == filter.ParentId);
        }

        if (filter.Assignee is { } assignee)
        {
            var id = assignee == "me" ? caller.Id : assignee;
            query = query.Where(x => x.AssigneeId == id);
        }

        if (filter.Label is not null)
        {
            query = query.Where(x => x.Labels.Contains(filter.Label));
        }

        if (filter.DueFrom is { } from)
        {
            query = query.Where(x => x.DueOn >= from);
        }

        if (filter.DueTo is { } to)
        {
            query = query.Where(x => x.DueOn <= to);
        }

        if (!string.IsNullOrWhiteSpace(filter.Query))
        {
            var pattern = "%" + filter.Query.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(x => EF.Functions.ILike(x.Title, pattern) || EF.Functions.ILike(x.Description, pattern));
        }

        var wanted = book.Rows.AsEnumerable();
        var statusFiltered = false;
        if (filter.StatusId is not null)
        {
            wanted = wanted.Where(x => x.Id == filter.StatusId || (StatusCategories.IsValid(filter.StatusId) && x.Id == book.DefaultOf(filter.StatusId).Id));
            statusFiltered = true;
        }

        if (filter.StatusCategory is not null)
        {
            wanted = wanted.Where(x => x.Category == filter.StatusCategory);
            statusFiltered = true;
        }

        if (filter.Status is not null)
        {
            wanted = wanted.Where(x => StatusRules.Legacy(x.Category, x.Key) == filter.Status);
            statusFiltered = true;
        }

        if (statusFiltered)
        {
            var statusIds = wanted.Select(x => x.Id).ToArray();
            query = query.Where(x => statusIds.Contains(x.StatusId));
        }

        if (page.After is { } after)
        {
            var split = after.Split(CursorSeparator, 2);
            if (split.Length == 2)
            {
                var (rank, id) = (split[0], split[1]);
                query = query.Where(x => string.Compare(x.Rank, rank) > 0 || (x.Rank == rank && string.Compare(x.Id, id) > 0));
            }
        }

        var rows = await query.OrderBy(x => x.Rank).ThenBy(x => x.Id).Take(page.FetchSize).ToListAsync(ct);
        var dtos = await ToDtosAsync(caller, rows, book, ct);
        return CursorPage.From(dtos, page.Limit, x => x.Rank + CursorSeparator + x.Id);
    }

    public async Task<WorkItemDto> GetAsync(Subject caller, string id, CancellationToken ct)
    {
        var row = await Db.WorkItems.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id, ct)
            ?? throw Problems.NotFound("Work item not found");
        return (await ToDtosAsync(caller, [row], await statuses.LoadAsync(caller.TenantId, ct), ct))[0];
    }

    public async Task<WorkItemDto> CreateAsync(Subject caller, JsonElement json, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var body = new Body(json, errors);
        var title = body.String("title")?.Trim();
        if (string.IsNullOrEmpty(title))
        {
            body.Error("title", "Title is required.");
        }

        var book = await statuses.LoadAsync(caller.TenantId, ct);
        var now = clock.GetUtcNow();
        var row = new WorkItemRow
        {
            Id = ids.Create(IdPrefixes.WorkItem), TenantId = caller.TenantId, Number = await NextNumberAsync(caller.TenantId, ct),
            Title = title ?? string.Empty, ReporterId = caller.Id, StatusId = book.ByKey(StatusKeys.Backlog).Id, CreatedAt = now, UpdatedAt = now,
        };
        await ApplyAsync(row, body, book, caller, create: true, errors, ct);
        Validation.ThrowIf(errors);

        row.CompletedAt = StatusCategories.IsClosed(book.For(row).Category) ? now : null;
        row.Rank = await RankAsync(row, body, moved: true, ct);
        Db.WorkItems.Add(row);
        Record(row, caller.Id, "created", new { title = row.Title });
        await ReplanScheduleAsync(row);
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        return (await ToDtosAsync(caller, [row], book, ct))[0];
    }

    public async Task<WorkItemDto> PatchAsync(Subject caller, string id, JsonElement json, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        var body = new Body(json, errors);
        var row = await Db.WorkItems.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id, ct)
            ?? throw Problems.NotFound("Work item not found");
        var book = await statuses.LoadAsync(caller.TenantId, ct);
        var before = book.For(row);
        var change = await ApplyAsync(row, body, book, caller, create: false, errors, ct);
        Validation.ThrowIf(errors);

        var now = clock.GetUtcNow();
        var after = book.For(row);
        if (change.Status)
        {
            row.CompletedAt = StatusCategories.IsClosed(after.Category) ? row.CompletedAt ?? now : null;
            Record(row, caller.Id, "status_changed", new { from = before.Name, to = after.Name });
        }

        if (change.Status || body.Has("position"))
        {
            row.Rank = await RankAsync(row, body, change.Status, ct);
        }

        if (change.Fields.Count > 0)
        {
            Record(row, caller.Id, "updated", new { fields = change.Fields });
        }

        if (change.Assignee)
        {
            Record(row, caller.Id, "assigned", new { assignee = row.AssigneeId, type = row.AssigneeType });
        }

        if (change.Schedule || change.Assignee)
        {
            await ReplanScheduleAsync(row);
        }

        row.UpdatedAt = now;
        await outbox.SaveChangesAndFlushMessagesAsync(ct);
        return (await ToDtosAsync(caller, [row], book, ct))[0];
    }

    public async Task DeleteAsync(Subject caller, string id, CancellationToken ct)
    {
        var tenant = caller.TenantId;
        var found = await Db.WorkItems.AnyAsync(x => x.TenantId == tenant && x.Id == id, ct);
        if (!found)
        {
            throw Problems.NotFound("Work item not found");
        }

        var doomed = await Db.WorkItems.Where(x => x.TenantId == tenant && (x.Id == id || x.ParentId == id)).Select(x => x.Id).ToListAsync(ct);
        await Db.Comments.Where(x => doomed.Contains(x.WorkItemId)).ExecuteDeleteAsync(ct);
        await Db.Activity.Where(x => doomed.Contains(x.WorkItemId)).ExecuteDeleteAsync(ct);
        await Db.WorkItems.Where(x => doomed.Contains(x.Id)).ExecuteDeleteAsync(ct);
    }

    /// <summary>Moves an item along with its task or pull request (called by the progress sync and assign-agent).</summary>
    public void MoveTo(WorkItemRow row, StatusRow target)
    {
        row.StatusId = target.Id;
        row.CompletedAt = StatusCategories.IsClosed(target.Category) ? clock.GetUtcNow() : null;
        row.UpdatedAt = clock.GetUtcNow();
    }

    public void Record(WorkItemRow row, string actorId, string kind, object data, string actorType = Assignees.User) =>
        Db.Activity.Add(new ActivityRow
        {
            Id = ids.Create(IdPrefixes.Activity), TenantId = row.TenantId, WorkItemId = row.Id, ActorType = actorType, ActorId = actorId,
            Kind = kind, Data = JsonSerializer.Serialize(data, JsonSerializerOptions.Web), At = clock.GetUtcNow(),
        });

    /// <summary>Starts a new schedule version and, for an agent-assigned auto-start item, queues the timer that fires at the next run.</summary>
    public async Task ReplanScheduleAsync(WorkItemRow row)
    {
        row.ScheduleVersion++;
        var schedule = Schedules.Read(row);
        row.ScheduleNextRunAt = schedule is null ? null : ScheduleMath.NextRun(schedule, clock.GetUtcNow());
        if (row.ScheduleNextRunAt is { } next && ScheduleMath.ShouldAutoStart(row.AssigneeType, schedule))
        {
            await outbox.ScheduleAsync(new StartScheduledWorkItem(row.TenantId, row.Id, row.ScheduleVersion, next), next);
        }
    }

    private async Task<IReadOnlyList<WorkItemDto>> ToDtosAsync(Subject caller, IReadOnlyList<WorkItemRow> rows, StatusBook book, CancellationToken ct)
    {
        var rowIds = rows.Select(x => x.Id).ToArray();
        var children = await Db.WorkItems.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.ParentId != null && rowIds.Contains(x.ParentId))
            .Select(x => new { x.ParentId, x.StatusId }).ToListAsync(ct);
        var comments = await Db.Comments.AsNoTracking().Where(x => rowIds.Contains(x.WorkItemId))
            .GroupBy(x => x.WorkItemId).Select(g => new { Id = g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Id, x => x.Count, ct);
        var taskIds = rows.Select(row => row.TaskId).OfType<string>().Distinct().ToArray();
        var owned = (await tasks.OwnedIdsAsync(caller, taskIds, ct)).ToHashSet(StringComparer.Ordinal);
        return rows.Select(row =>
        {
            var status = book.For(row);
            var kids = children.Where(x => x.ParentId == row.Id).ToList();
            var done = kids.Count(x => StatusCategories.IsClosed(book.Find(x.StatusId)?.Category ?? StatusCategories.Backlog));
            return new WorkItemDto(row.Id, KeyPrefix + row.Number, row.Title, row.Description, row.ProjectId, row.SprintId, row.ParentId,
                StatusRules.Legacy(status.Category, status.Key), row.Priority, row.Labels,
                row.AssigneeId is null ? null : new AssigneeDto(row.AssigneeType!, row.AssigneeId), row.ReporterId, row.DueOn, row.StartOn,
                status.Id, row.SpaceId, Schedules.ToDto(row), Schedules.ReadChecklist(row.Checklist), row.ResourceIds, kids.Count, done,
                comments.GetValueOrDefault(row.Id), row.TaskId is { } taskId && owned.Contains(taskId) ? taskId : null, status.Category, row.PullRequestId, row.Rank, row.CreatedAt, row.UpdatedAt,
                row.CompletedAt);
        }).ToList();
    }

    private async Task<long> NextNumberAsync(string tenantId, CancellationToken ct) =>
        (await Db.Database.SqlQuery<long>($"""
            INSERT INTO work_items.counters (tenant_id, value) VALUES ({tenantId}, 1)
            ON CONFLICT (tenant_id) DO UPDATE SET value = work_items.counters.value + 1
            RETURNING value AS "Value"
            """).ToListAsync(ct)).Single();

    private async Task<string> RankAsync(WorkItemRow row, Body body, bool moved, CancellationToken ct)
    {
        var column = await Db.WorkItems.AsNoTracking().Where(x => x.TenantId == row.TenantId && x.StatusId == row.StatusId && x.Id != row.Id)
            .OrderBy(x => x.Rank).ThenBy(x => x.Id).Select(x => new { x.Id, x.Rank }).ToListAsync(ct);
        if (body.Get("position") is { ValueKind: JsonValueKind.Object } position)
        {
            var afterId = position.TryGetProperty("after_id", out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (afterId is null)
            {
                return Safe(null, column.FirstOrDefault()?.Rank);
            }

            var index = column.FindIndex(x => x.Id == afterId);
            if (index < 0)
            {
                throw Problems.Validation(new Dictionary<string, string[]> { ["position.after_id"] = ["The item is not in the target column."] });
            }

            return Safe(column[index].Rank, index + 1 < column.Count ? column[index + 1].Rank : null);
        }

        return moved || row.Rank.Length == 0 ? Safe(column.LastOrDefault()?.Rank, null) : row.Rank;
    }

    private static string Safe(string? before, string? after) =>
        after is not null && string.CompareOrdinal(before ?? string.Empty, after) >= 0 ? Rank.Between(before, null) : Rank.Between(before, after);

    private sealed record Change(bool Status, bool Assignee, bool Schedule, List<string> Fields);

    private async Task<Change> ApplyAsync(WorkItemRow row, Body body, StatusBook book, Subject caller, bool create,
        Dictionary<string, string[]> errors, CancellationToken ct)
    {
        var fields = new List<string>();
        bool statusChanged = false, assigneeChanged = false, scheduleChanged = false;

        if (!create && body.Has("title"))
        {
            var title = body.String("title")?.Trim();
            if (string.IsNullOrEmpty(title))
            {
                body.Error("title", "Title cannot be empty.");
            }
            else if (title != row.Title)
            {
                row.Title = title;
                fields.Add("title");
            }
        }

        if (body.Has("description"))
        {
            var description = body.String("description") ?? string.Empty;
            if (description != row.Description)
            {
                row.Description = description;
                fields.Add("description");
            }
        }

        if (body.Has("project_id"))
        {
            row.ProjectId = body.String("project_id");
        }

        if (body.Has("priority"))
        {
            var priority = body.String("priority");
            if (priority is null || !Priorities.Contains(priority))
            {
                body.Error("priority", "Must be one of: " + string.Join(", ", Priorities) + ".");
            }
            else if (priority != row.Priority)
            {
                row.Priority = priority;
                fields.Add("priority");
            }
        }

        if (body.Has("labels"))
        {
            if (body.Get("labels") is { ValueKind: JsonValueKind.Array } labels && labels.EnumerateArray().All(x => x.ValueKind == JsonValueKind.String))
            {
                row.Labels = labels.EnumerateArray().Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
                fields.Add("labels");
            }
            else
            {
                body.Error("labels", "Must be an array of strings.");
            }
        }

        if (body.Has("due_on"))
        {
            row.DueOn = body.Date("due_on");
            fields.Add("due_on");
        }

        if (body.Has("start_on"))
        {
            row.StartOn = body.Date("start_on");
            fields.Add("start_on");
        }

        if (body.Has("checklist"))
        {
            row.Checklist = JsonSerializer.Serialize(ReadChecklist(body), JsonSerializerOptions.Web);
            fields.Add("checklist");
        }

        if (body.Has("status_id") && !body.IsNull("status_id"))
        {
            var status = book.Find(body.String("status_id"));
            if (status is null)
            {
                body.Error("status_id", "Unknown status.");
            }
            else if (status.Id != row.StatusId || create)
            {
                row.StatusId = status.Id;
                statusChanged = true;
            }
        }
        else if (body.Has("status") && !body.IsNull("status"))
        {
            var key = StatusRules.KeyOfLegacy(body.String("status"));
            if (key is null)
            {
                body.Error("status", "Must be one of: backlog, todo, in_progress, review, done.");
            }
            else if (book.ByKey(key).Id != row.StatusId || create)
            {
                row.StatusId = book.ByKey(key).Id;
                statusChanged = true;
            }
        }

        if (body.Has("space_id"))
        {
            var spaceId = body.String("space_id");
            if (spaceId is not null && !await Db.Spaces.AnyAsync(x => x.TenantId == row.TenantId && x.Id == spaceId && x.OwnerId == caller.Id, ct))
            {
                body.Error("space_id", "Unknown space.");
            }
            else
            {
                row.SpaceId = spaceId;
            }
        }

        if (body.Has("sprint_id"))
        {
            var sprintId = body.String("sprint_id");
            if (sprintId is not null && !await Db.Sprints.AnyAsync(x => x.TenantId == row.TenantId && x.Id == sprintId, ct))
            {
                body.Error("sprint_id", "Unknown sprint.");
            }
            else
            {
                row.SprintId = sprintId;
            }
        }

        if (body.Has("parent_id"))
        {
            var parentId = body.String("parent_id");
            if (parentId is not null && (parentId == row.Id
                    || !await Db.WorkItems.AnyAsync(x => x.TenantId == row.TenantId && x.Id == parentId && x.ParentId == null, ct)))
            {
                body.Error("parent_id", "Unknown parent item (sub-tasks go one level deep).");
            }
            else
            {
                row.ParentId = parentId;
            }
        }

        if (body.Get("resource_ids") is { } selected)
        {
            if (selected.ValueKind != JsonValueKind.Array || selected.GetArrayLength() > 12 ||
                selected.EnumerateArray().Any(id => id.ValueKind != JsonValueKind.String ||
                    id.GetString() is not { Length: > 0 and <= 120 }))
            {
                body.Error("resource_ids", "Choose up to 12 valid resource IDs.");
            }
            else
            {
                var ids = selected.EnumerateArray().Select(id => id.GetString()!).Distinct(StringComparer.Ordinal).ToArray();
                if (ids.Length > 0 && row.ProjectId is not { Length: > 0 })
                    body.Error("resource_ids", "Select a project to attach resources.");
                else
                {
                    if (ids.Length > 0)
                        await resources.ResolveSelectionsAsync(caller.TenantId, row.ProjectId!, caller.Id, ids, ct);
                    row.ResourceIds = ids;
                    fields.Add("resource_ids");
                }
            }
        }

        if (body.Has("assignee"))
        {
            assigneeChanged = await ApplyAssigneeAsync(row, body, caller, ct);
        }

        if (body.Has("schedule"))
        {
            scheduleChanged = ApplySchedule(row, body);
        }

        return new Change(statusChanged, assigneeChanged, scheduleChanged, fields);
    }

    private async Task<bool> ApplyAssigneeAsync(WorkItemRow row, Body body, Subject caller, CancellationToken ct)
    {
        var (oldType, oldId) = (row.AssigneeType, row.AssigneeId);
        if (body.IsNull("assignee"))
        {
            (row.AssigneeType, row.AssigneeId) = (null, null);
        }
        else if (body.Get("assignee") is { ValueKind: JsonValueKind.Object } assignee
                 && assignee.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                 && assignee.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                 && type.GetString() is Assignees.User or Assignees.Agent && !string.IsNullOrWhiteSpace(id.GetString()))
        {
            var kind = type.GetString()!;
            if (Assignees.IsAgent(kind) && await agents.CurrentAsync(caller, id.GetString()!, ct) is null)
            {
                body.Error("assignee", "Unknown agent.");
                return false;
            }

            (row.AssigneeType, row.AssigneeId) = (kind, id.GetString());
        }
        else
        {
            body.Error("assignee", "Must be null or {type: user|agent, id}.");
            return false;
        }

        return (oldType, oldId) != (row.AssigneeType, row.AssigneeId);
    }

    private static bool ApplySchedule(WorkItemRow row, Body body)
    {
        if (body.IsNull("schedule"))
        {
            var had = row.ScheduleStartsAt is not null;
            (row.ScheduleStartsAt, row.ScheduleDurationMinutes, row.ScheduleRecurrence, row.ScheduleAutoStart) = (null, null, null, false);
            return had;
        }

        if (body.Get("schedule") is not { ValueKind: JsonValueKind.Object } json)
        {
            body.Error("schedule", "Must be null or an object.");
            return false;
        }

        var inner = new Body(json, new Dictionary<string, string[]>());
        var startsText = inner.String("starts_at");
        if (!DateTimeOffset.TryParse(startsText, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var startsAt))
        {
            body.Error("schedule.starts_at", "A date-time is required.");
            return false;
        }

        var recurrence = inner.String("recurrence");
        if (!string.IsNullOrWhiteSpace(recurrence) && !Recurrence.TryParse(recurrence, out _))
        {
            body.Error("schedule.recurrence", "Not a supported RRULE (FREQ=DAILY|WEEKLY|MONTHLY|YEARLY with INTERVAL, BYDAY, BYMONTHDAY, COUNT, UNTIL).");
            return false;
        }

        int? duration = null;
        if (json.TryGetProperty("duration_minutes", out var minutes) && minutes.ValueKind != JsonValueKind.Null)
        {
            if (minutes.ValueKind != JsonValueKind.Number || !minutes.TryGetInt32(out var value) || value <= 0)
            {
                body.Error("schedule.duration_minutes", "Must be a positive integer.");
                return false;
            }

            duration = value;
        }

        var autoStart = json.TryGetProperty("auto_start", out var flag) && flag.ValueKind == JsonValueKind.True;
        row.ScheduleStartsAt = startsAt;
        row.ScheduleDurationMinutes = duration;
        row.ScheduleRecurrence = string.IsNullOrWhiteSpace(recurrence) ? null : recurrence.Trim();
        row.ScheduleAutoStart = autoStart;
        return true;
    }

    private List<ChecklistItemDto> ReadChecklist(Body body)
    {
        var items = new List<ChecklistItemDto>();
        if (body.Get("checklist") is not { ValueKind: JsonValueKind.Array } array)
        {
            body.Error("checklist", "Must be an array.");
            return items;
        }

        foreach (var element in array.EnumerateArray())
        {
            var inner = new Body(element, new Dictionary<string, string[]>());
            var text = element.ValueKind == JsonValueKind.Object ? inner.String("text") : null;
            if (string.IsNullOrWhiteSpace(text))
            {
                body.Error("checklist", "Every item needs text.");
                continue;
            }

            var id = inner.String("id");
            items.Add(new ChecklistItemDto(string.IsNullOrEmpty(id) ? ids.Create(IdPrefixes.Checklist) : id, text.Trim(),
                element.TryGetProperty("done", out var done) && done.ValueKind == JsonValueKind.True));
        }

        return items;
    }
}

internal static class Schedules
{
    public static ScheduleData? Read(WorkItemRow row) => row.ScheduleStartsAt is { } startsAt
        ? new ScheduleData(startsAt, row.ScheduleDurationMinutes, row.ScheduleRecurrence, row.ScheduleAutoStart) : null;

    public static ScheduleDto? ToDto(WorkItemRow row) => row.ScheduleStartsAt is { } startsAt
        ? new ScheduleDto(startsAt, row.ScheduleDurationMinutes, row.ScheduleRecurrence, row.ScheduleAutoStart, row.ScheduleNextRunAt) : null;

    public static IReadOnlyList<ChecklistItemDto> ReadChecklist(string json) =>
        JsonSerializer.Deserialize<List<ChecklistItemDto>>(json, JsonSerializerOptions.Web) ?? [];
}
