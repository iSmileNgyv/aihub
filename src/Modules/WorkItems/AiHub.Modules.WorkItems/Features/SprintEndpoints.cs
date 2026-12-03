using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.WorkItems.Contracts;
using AiHub.Modules.WorkItems.Domain;
using AiHub.Modules.WorkItems.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.WorkItems.Features;

internal sealed record BurndownPoint(DateOnly Day, double Remaining, double Ideal);

internal sealed record SprintDto(string Id, string Name, string Goal, string? ProjectId, string State, DateOnly StartsOn, DateOnly EndsOn,
    IReadOnlyDictionary<string, int> Counts, double PointsTotal, double PointsDone, IReadOnlyList<BurndownPoint> Burndown);

internal sealed class SprintEndpoints : IEndpoint
{
    private const string IdName = "sprint_id";
    private const string ItemRoute = Routes.Sprints + "/{" + IdName + "}";
    private const string Planned = "planned";
    private const string Active = "active";
    private const string Closed = "closed";
    private const int MaxBurndownDays = 120;

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Routes.Sprints, async (string? project_id, string? state, string? cursor, int? limit, WorkItemScope scope, WorkItemsDbContext db,
                StatusStore statuses, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var page = PageRequest.Create(cursor, limit);
                var query = db.Sprints.AsNoTracking().Where(x => x.TenantId == caller.TenantId);
                if (project_id is not null)
                {
                    query = query.Where(x => x.ProjectId == project_id);
                }

                if (state is not null)
                {
                    query = query.Where(x => x.State == state);
                }

                if (page.After is { } after)
                {
                    query = query.Where(x => string.Compare(x.Id, after) > 0);
                }

                var rows = await query.OrderBy(x => x.Id).Take(page.FetchSize).ToListAsync(ct);
                var book = await statuses.LoadAsync(caller.TenantId, ct);
                var dtos = new List<SprintDto>();
                foreach (var row in rows)
                {
                    dtos.Add(await ToDtoAsync(db, book, row, withBurndown: false, ct));
                }

                return TypedResults.Ok(CursorPage.From(dtos, page.Limit, x => x.Id));
            })
            .RequirePermission(WorkItemPermissions.SprintsRead).WithName("getSprints");

        routes.MapPost(Routes.Sprints, async (JsonElement? body, WorkItemScope scope, WorkItemsDbContext db, StatusStore statuses, IPrefixedIdGenerator ids,
                CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var errors = new Dictionary<string, string[]>();
                var reader = new Body(Validation.Required(body), errors);
                var name = reader.String("name")?.Trim();
                var (starts, ends) = (reader.Date("starts_on"), reader.Date("ends_on"));
                if (string.IsNullOrEmpty(name))
                {
                    errors["name"] = ["Name is required."];
                }

                CheckDates(errors, starts, ends);
                Validation.ThrowIf(errors);
                var row = new SprintRow
                {
                    Id = ids.Create(IdPrefixes.Sprint), TenantId = caller.TenantId, ProjectId = reader.String("project_id"), Name = name!,
                    Goal = reader.String("goal") ?? string.Empty, StartsOn = starts!.Value, EndsOn = ends!.Value,
                };
                db.Sprints.Add(row);
                await db.SaveChangesAsync(ct);
                return TypedResults.Created((string?)null, await ToDtoAsync(db, await statuses.LoadAsync(caller.TenantId, ct), row, true, ct));
            })
            .RequirePermission(WorkItemPermissions.SprintsManage).WithTenantIdempotency().WithName("postSprints");

        routes.MapGet(ItemRoute, async ([FromRoute(Name = IdName)] string id, WorkItemScope scope, WorkItemsDbContext db, StatusStore statuses, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var row = await FindAsync(db, caller, id, track: false, ct);
                return TypedResults.Ok(await ToDtoAsync(db, await statuses.LoadAsync(caller.TenantId, ct), row, true, ct));
            })
            .RequirePermission(WorkItemPermissions.SprintsRead).WithName("getSprintsById");

        routes.MapPatch(ItemRoute, async ([FromRoute(Name = IdName)] string id, JsonElement? body, WorkItemScope scope, WorkItemsDbContext db,
                StatusStore statuses, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var row = await FindAsync(db, caller, id, track: true, ct);
                var errors = new Dictionary<string, string[]>();
                var json = Validation.Required(body);
                var reader = new Body(json, errors);
                if (reader.Has("name"))
                {
                    var name = reader.String("name")?.Trim();
                    if (string.IsNullOrEmpty(name))
                    {
                        errors["name"] = ["Name cannot be empty."];
                    }
                    else
                    {
                        row.Name = name;
                    }
                }

                if (reader.Has("goal"))
                {
                    row.Goal = reader.String("goal") ?? string.Empty;
                }

                var (starts, ends) = (reader.Has("starts_on") ? reader.Date("starts_on") : row.StartsOn, reader.Has("ends_on") ? reader.Date("ends_on") : row.EndsOn);
                CheckDates(errors, starts, ends);
                var book = await statuses.LoadAsync(caller.TenantId, ct);
                var newState = reader.Has("state") ? reader.String("state") : null;
                if (newState is not null && newState is not (Planned or Active or Closed))
                {
                    errors["state"] = ["Must be planned, active or closed."];
                }

                Validation.ThrowIf(errors);
                (row.StartsOn, row.EndsOn) = (starts!.Value, ends!.Value);
                if (newState == Active && row.State != Active)
                {
                    if (await db.Sprints.AnyAsync(x => x.TenantId == caller.TenantId && x.ProjectId == row.ProjectId && x.State == Active && x.Id != id, ct))
                    {
                        throw Problems.Conflict("sprint_already_active", "The project already has an active sprint");
                    }

                    row.State = Active;
                }
                else if (newState == Closed && row.State != Closed)
                {
                    string? carryOver = json.TryGetProperty("carry_over_to", out var target) && target.ValueKind == JsonValueKind.String ? target.GetString() : null;
                    if (carryOver is not null && !await db.Sprints.AnyAsync(x => x.TenantId == caller.TenantId && x.Id == carryOver && x.Id != id, ct))
                    {
                        throw Problems.Validation(new Dictionary<string, string[]> { ["carry_over_to"] = ["Unknown sprint."] });
                    }

                    var finished = book.Rows.Where(x => StatusCategories.IsClosed(x.Category)).Select(x => x.Id).ToArray();
                    await db.WorkItems.Where(x => x.TenantId == caller.TenantId && x.SprintId == id && !finished.Contains(x.StatusId))
                        .ExecuteUpdateAsync(set => set.SetProperty(x => x.SprintId, carryOver), ct);
                    row.State = Closed;
                }
                else if (newState == Planned && row.State == Planned)
                {
                    row.State = Planned;
                }
                else if (newState is not null && newState != row.State)
                {
                    throw Problems.Conflict("invalid_sprint_state", "This sprint state change is not allowed");
                }

                await db.SaveChangesAsync(ct);
                return TypedResults.Ok(await ToDtoAsync(db, book, row, true, ct));
            })
            .RequirePermission(WorkItemPermissions.SprintsManage).WithName("patchSprints");

        routes.MapDelete(ItemRoute, async ([FromRoute(Name = IdName)] string id, WorkItemScope scope, WorkItemsDbContext db, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var row = await FindAsync(db, caller, id, track: true, ct);
                await db.WorkItems.Where(x => x.TenantId == caller.TenantId && x.SprintId == id).ExecuteUpdateAsync(set => set.SetProperty(x => x.SprintId, (string?)null), ct);
                db.Sprints.Remove(row);
                await db.SaveChangesAsync(ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(WorkItemPermissions.SprintsManage).WithName("deleteSprints");
    }

    private static void CheckDates(Dictionary<string, string[]> errors, DateOnly? starts, DateOnly? ends)
    {
        if (starts is null && !errors.ContainsKey("starts_on"))
        {
            errors["starts_on"] = ["Start date is required."];
        }

        if (ends is null && !errors.ContainsKey("ends_on"))
        {
            errors["ends_on"] = ["End date is required."];
        }

        if (starts is { } s && ends is { } e && e < s)
        {
            errors["ends_on"] = ["The end date cannot be before the start date."];
        }
    }

    private static async Task<SprintRow> FindAsync(WorkItemsDbContext db, Subject caller, string id, bool track, CancellationToken ct)
    {
        var query = track ? db.Sprints.AsQueryable() : db.Sprints.AsNoTracking();
        return await query.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id, ct) ?? throw Problems.NotFound("Sprint not found");
    }

    private static async Task<SprintDto> ToDtoAsync(WorkItemsDbContext db, StatusBook book, SprintRow row, bool withBurndown, CancellationToken ct)
    {
        var items = await db.WorkItems.AsNoTracking().Where(x => x.TenantId == row.TenantId && x.SprintId == row.Id)
            .Select(x => new { x.StatusId, x.CompletedAt }).ToListAsync(ct);
        var counts = items.GroupBy(x => book.Find(x.StatusId) is { } status ? StatusRules.Legacy(status.Category, status.Key) : StatusKeys.Backlog)
            .ToDictionary(g => g.Key, g => g.Count());
        var burndown = new List<BurndownPoint>();
        if (withBurndown)
        {
            var total = items.Count;
            var days = Math.Min(row.EndsOn.DayNumber - row.StartsOn.DayNumber, MaxBurndownDays);
            for (var day = 0; day <= days; day++)
            {
                var date = row.StartsOn.AddDays(day);
                var endOfDay = new DateTimeOffset(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);
                var done = items.Count(x => x.CompletedAt is { } at && at <= endOfDay);
                burndown.Add(new BurndownPoint(date, total - done, days == 0 ? 0 : total - ((double)total * day / days)));
            }
        }

        return new SprintDto(row.Id, row.Name, row.Goal, row.ProjectId, row.State, row.StartsOn, row.EndsOn, counts, 0, 0, burndown);
    }
}
