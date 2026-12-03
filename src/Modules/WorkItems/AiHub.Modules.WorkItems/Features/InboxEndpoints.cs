using System.Text.Json;
using System.Text.Json.Nodes;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.BuildingBlocks.Realtime;
using AiHub.Modules.WorkItems.Realtime;
using AiHub.Modules.WorkItems.Contracts;
using AiHub.Modules.WorkItems.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.WorkItems.Features;

internal sealed record SuggestionDto(string Id, string Source, string Title, string Description, string? ProjectId, string? TaskId,
    IReadOnlyList<string> Evidence, JsonElement Proposed, string State, string? WorkItemId, DateTimeOffset CreatedAt)
{
    public static SuggestionDto From(SuggestionRow row) => new(row.Id, row.Source, row.Title, row.Description, row.ProjectId, row.TaskId,
        JsonSerializer.Deserialize<List<string>>(row.Evidence) ?? [], JsonSerializer.Deserialize<JsonElement>(row.Proposed), row.State,
        row.WorkItemId, row.CreatedAt);
}

internal static class SuggestionStates
{
    public const string Open = "open";
    public const string Accepted = "accepted";
    public const string Dismissed = "dismissed";
}

/// <summary>Adds suggestions for other modules (failed UI test, preview error, agent).</summary>
internal sealed class InboxSuggestions(WorkItemsDbContext db, IPrefixedIdGenerator ids, TimeProvider clock, IRealtimePublisher realtime,
    IOptions<InboxOptions> options) : IInboxSuggestions
{
    private static readonly string[] Sources = [InboxSources.UiTest, InboxSources.PreviewError, InboxSources.Agent];

    public async Task<string> AddAsync(InboxSuggestionDraft draft, CancellationToken cancellationToken) =>
        (await CreateAsync(draft, null, cancellationToken)).Id;

    public async Task<InboxReportResult> ReportAsync(InboxSuggestionReport report, CancellationToken ct)
    {
        var draft = report.Draft;
        if (string.IsNullOrWhiteSpace(report.Fingerprint) || report.Fingerprint.Length > FingerprintMaxLength)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["fingerprint"] = ["A fingerprint of up to 128 characters is required."] });
        }

        var now = clock.GetUtcNow();
        var settings = options.Value;
        var since = now - settings.DuplicateWindow;
        var known = await db.Suggestions.Where(x => x.TenantId == draft.TenantId && x.OwnerId == draft.OwnerId && x.Fingerprint == report.Fingerprint
                                                    && (x.State == SuggestionStates.Open || (x.LastSeenAt ?? x.CreatedAt) >= since))
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        if (known is not null)
        {
            known.Occurrences++;
            known.LastSeenAt = now;
            await db.SaveChangesAsync(ct);
            return new InboxReportResult(InboxReportOutcome.Duplicate, known.Id);
        }

        var hourAgo = now.AddHours(-1);
        var recent = await db.Suggestions.CountAsync(x => x.TenantId == draft.TenantId && x.OwnerId == draft.OwnerId && x.Source == draft.Source
                                                          && x.Fingerprint != null && x.CreatedAt >= hourAgo, ct);
        if (recent >= settings.MaxNewPerHour)
        {
            return new InboxReportResult(InboxReportOutcome.RateLimited, null);
        }

        return new InboxReportResult(InboxReportOutcome.Created, (await CreateAsync(draft, report.Fingerprint, ct)).Id);
    }

    internal const int FingerprintMaxLength = 128;

    private async Task<SuggestionRow> CreateAsync(InboxSuggestionDraft draft, string? fingerprint, CancellationToken cancellationToken)
    {
        if (!Sources.Contains(draft.Source) || string.IsNullOrWhiteSpace(draft.Title))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["suggestion"] = ["A known source and a title are required."] });
        }

        var proposed = new JsonObject { ["title"] = draft.Title, ["description"] = draft.Description ?? string.Empty, ["project_id"] = draft.ProjectId };
        var row = new SuggestionRow
        {
            Id = ids.Create(IdPrefixes.Suggestion), TenantId = draft.TenantId, OwnerId = draft.OwnerId, Source = draft.Source, Title = draft.Title.Trim(),
            Description = draft.Description ?? string.Empty, ProjectId = draft.ProjectId, TaskId = draft.TaskId,
            Evidence = JsonSerializer.Serialize(draft.Evidence ?? []), Proposed = proposed.ToJsonString(), CreatedAt = clock.GetUtcNow(),
            Fingerprint = fingerprint, LastSeenAt = clock.GetUtcNow(),
        };
        db.Suggestions.Add(row);
        await db.SaveChangesAsync(cancellationToken);
        var group = RealtimeGroups.User(row.TenantId, row.OwnerId);
        await realtime.PublishAsync(RealtimeHubs.Tasks, group, WorkItemEvents.InboxSuggestionAdded, CancellationToken.None, SuggestionDto.From(row));
        await realtime.PublishAsync(RealtimeHubs.Notifications, group, WorkItemEvents.Notification, CancellationToken.None,
            new NotificationPush(row.Id, WorkItemEvents.InboxEvent, row.Title, row.Description, "/inbox", row.TaskId, row.CreatedAt));
        return row;
    }
}

internal sealed class InboxOptions
{
    public const string Section = "WorkItems:Inbox";

    /// <summary>A problem answered (accepted or dismissed) within this window is not suggested again.</summary>
    public TimeSpan DuplicateWindow { get; set; } = TimeSpan.FromHours(24);

    /// <summary>New automatic suggestions per owner and source per hour; the rest are dropped.</summary>
    public int MaxNewPerHour { get; set; } = 10;
}

internal sealed class InboxEndpoints : IEndpoint
{
    private const string IdName = "suggestion_id";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Routes.Inbox, async (string? source, string? project_id, string? state, string? cursor, int? limit, WorkItemScope scope,
                WorkItemsDbContext db, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var page = PageRequest.Create(cursor, limit);
                var wanted = state ?? SuggestionStates.Open;
                var query = db.Suggestions.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.OwnerId == caller.Id && x.State == wanted);
                if (source is not null)
                {
                    query = query.Where(x => x.Source == source);
                }

                if (project_id is not null)
                {
                    query = query.Where(x => x.ProjectId == project_id);
                }

                if (page.After is { } after)
                {
                    query = query.Where(x => string.Compare(x.Id, after) < 0);
                }

                var rows = await query.OrderByDescending(x => x.Id).Take(page.FetchSize).ToListAsync(ct);
                return TypedResults.Ok(CursorPage.From(rows.Select(SuggestionDto.From).ToList(), page.Limit, x => x.Id));
            })
            .RequirePermission(WorkItemPermissions.InboxSelf).WithName("getInboxSuggestions");

        routes.MapPost(Routes.Inbox + "/{" + IdName + "}/accept", async ([FromRoute(Name = IdName)] string id, JsonElement? body, WorkItemScope scope,
                WorkItemsDbContext db, WorkItemService service, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var row = await OpenAsync(db, caller, id, ct);
                var merged = JsonNode.Parse(row.Proposed)!.AsObject();
                if (body is { ValueKind: JsonValueKind.Object } json && json.TryGetProperty("overrides", out var overrides) && overrides.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in overrides.EnumerateObject())
                    {
                        merged[property.Name] = JsonNode.Parse(property.Value.GetRawText());
                    }
                }

                var created = await service.CreateAsync(caller, JsonSerializer.Deserialize<JsonElement>(merged.ToJsonString()), ct);
                row.State = SuggestionStates.Accepted;
                row.WorkItemId = created.Id;
                await db.SaveChangesAsync(ct);
                return TypedResults.Created((string?)null, created);
            })
            .RequirePermission(WorkItemPermissions.InboxSelf).WithName("postInboxSuggestionsAccept");

        routes.MapPost(Routes.Inbox + "/{" + IdName + "}/dismiss", async ([FromRoute(Name = IdName)] string id, WorkItemScope scope, WorkItemsDbContext db,
                CancellationToken ct) =>
            {
                var row = await OpenAsync(db, await scope.CallerAsync(ct), id, ct);
                row.State = SuggestionStates.Dismissed;
                await db.SaveChangesAsync(ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(WorkItemPermissions.InboxSelf).WithName("postInboxSuggestionsDismiss");
    }

    private static async Task<SuggestionRow> OpenAsync(WorkItemsDbContext db, Subject caller, string id, CancellationToken ct)
    {
        var row = await db.Suggestions.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.OwnerId == caller.Id && x.Id == id, ct)
            ?? throw Problems.NotFound("Suggestion not found");
        return row.State == SuggestionStates.Open ? row : throw Problems.Conflict("suggestion_closed", "The suggestion was already answered");
    }
}
