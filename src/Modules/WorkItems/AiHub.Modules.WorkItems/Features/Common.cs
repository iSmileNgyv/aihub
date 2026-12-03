using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.WorkItems.Domain;
using AiHub.Modules.WorkItems.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.WorkItems.Features;

internal static class Routes
{
    public const string WorkItems = "/work-items";
    public const string WorkItemId = "work_item_id";
    public const string Statuses = "/work-item-statuses";
    public const string Spaces = "/spaces";
    public const string Sprints = "/sprints";
    public const string Inbox = "/inbox/suggestions";
}

internal static class IdPrefixes
{
    public const string WorkItem = "wi";
    public const string Status = "sts";
    public const string Space = "spc";
    public const string Sprint = "spr";
    public const string Comment = "cmt";
    public const string Activity = "act";
    public const string Suggestion = "sug";
    public const string Checklist = "chk";
}

internal sealed class WorkItemScope(ICurrentTenant tenant, ICurrentUser user)
{
    public async Task<Subject> CallerAsync(CancellationToken ct) =>
        Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);
}

internal sealed record AssigneeDto(string Type, string Id);

internal sealed record ChecklistItemDto(string Id, string Text, bool Done);

internal sealed record ScheduleDto(DateTimeOffset StartsAt, int? DurationMinutes, string? Recurrence, bool AutoStart, DateTimeOffset? NextRunAt);

internal sealed record WorkItemDto(string Id, string Key, string Title, string Description, string? ProjectId, string? SprintId, string? ParentId,
    string Status, string Priority, IReadOnlyList<string> Labels, AssigneeDto? Assignee, string ReporterId, DateOnly? DueOn, DateOnly? StartOn,
    string StatusId, string? SpaceId, ScheduleDto? Schedule, IReadOnlyList<ChecklistItemDto> Checklist, string[] ResourceIds, int SubtaskCount, int SubtaskDone,
    int CommentCount, string? TaskId, string StatusCategory, string? PullRequestId, string Rank, DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt, DateTimeOffset? CompletedAt);

internal sealed record StatusDto(string Id, string Name, string Category, string? Color, int Position, string? ProjectId, string? SpaceId, bool System);

/// <summary>The statuses of a tenant, seeded with the default set on first use.</summary>
internal sealed class StatusBook(IReadOnlyList<StatusRow> rows)
{
    public IReadOnlyList<StatusRow> Rows => rows;

    /// <summary>A status by id; a bare category name (<c>started</c>) stands for that category's default status.</summary>
    public StatusRow? Find(string? idOrCategory) => idOrCategory is null ? null
        : rows.FirstOrDefault(x => x.Id == idOrCategory)
            ?? (StatusCategories.IsValid(idOrCategory) ? DefaultOf(idOrCategory) : null);

    public StatusRow DefaultOf(string category) => rows.Where(x => x.Category == category)
        .OrderByDescending(x => x.System).ThenBy(x => x.Position).First();

    public StatusRow ByKey(string key) => rows.First(x => x.Key == key);

    public StatusRow For(WorkItemRow item) => Find(item.StatusId) ?? DefaultOf(StatusCategories.Backlog);
}

internal sealed class StatusStore(WorkItemsDbContext db, IPrefixedIdGenerator ids)
{
    public async Task<StatusBook> LoadAsync(string tenantId, CancellationToken ct)
    {
        var rows = await db.Statuses.Where(x => x.TenantId == tenantId).ToListAsync(ct);
        if (!rows.Any(x => x.System))
        {
            var position = 0;
            foreach (var template in StatusRules.Defaults)
            {
                db.Statuses.Add(new StatusRow
                {
                    Id = ids.Create(IdPrefixes.Status), TenantId = tenantId, Name = template.Name, Category = template.Category,
                    Color = template.Color, Position = position++, Key = template.Key,
                });
            }

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // Another request seeded the same tenant first.
                db.ChangeTracker.Clear();
            }

            rows = await db.Statuses.Where(x => x.TenantId == tenantId).ToListAsync(ct);
        }

        return new StatusBook(rows.OrderBy(x => x.Position).ThenBy(x => x.Id).ToList());
    }
}

/// <summary>Reads typed values from a request body and tells "absent" from "null".</summary>
internal sealed class Body(JsonElement root, Dictionary<string, string[]> errors)
{
    public bool Has(string name) => root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out _);

    public bool IsNull(string name) => root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Null;

    public JsonElement? Get(string name) => Has(name) ? root.GetProperty(name) : null;

    public string? String(string name)
    {
        if (!root.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            Error(name, "Must be a string.");
            return null;
        }

        return value.GetString();
    }

    public DateOnly? Date(string name)
    {
        var text = String(name);
        if (text is null)
        {
            return null;
        }

        if (DateOnly.TryParseExact(text, "yyyy-MM-dd", out var date))
        {
            return date;
        }

        Error(name, "Must be a date (yyyy-MM-dd).");
        return null;
    }

    public void Error(string name, string message) =>
        errors[name] = [.. errors.GetValueOrDefault(name) ?? [], message];
}

internal static class Validation
{
    public static void ThrowIf(Dictionary<string, string[]> errors)
    {
        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }
    }

    public static JsonElement Required(JsonElement? body) =>
        body is { ValueKind: JsonValueKind.Object } value ? value
            : throw Problems.BadRequest(ProblemCodes.BadRequest, "Bad request", "A JSON object body is required.");
}
