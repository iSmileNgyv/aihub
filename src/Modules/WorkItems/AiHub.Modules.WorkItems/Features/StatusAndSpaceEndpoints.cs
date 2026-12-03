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

internal sealed class StatusEndpoints : IEndpoint
{
    private const string IdName = "status_id";
    private const string ItemRoute = Routes.Statuses + "/{" + IdName + "}";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Routes.Statuses, async (string? project_id, string? space_id, WorkItemScope scope, StatusStore store, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var book = await store.LoadAsync(caller.TenantId, ct);
                return TypedResults.Ok(book.Rows
                    .Where(x => x.System || (x.OwnerId == caller.Id && (x.ProjectId is null || x.ProjectId == project_id) && (x.SpaceId is null || x.SpaceId == space_id)))
                    .Select(Dto));
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithName("getWorkItemStatuses");

        routes.MapPost(Routes.Statuses, async (JsonElement? body, WorkItemScope scope, StatusStore store, WorkItemsDbContext db,
                IPrefixedIdGenerator ids, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var errors = new Dictionary<string, string[]>();
                var reader = new Body(Validation.Required(body), errors);
                var name = reader.String("name")?.Trim();
                var category = reader.String("category");
                if (string.IsNullOrEmpty(name))
                {
                    errors["name"] = ["Name is required."];
                }

                if (!StatusCategories.IsValid(category))
                {
                    errors["category"] = ["Must be one of: " + string.Join(", ", StatusCategories.All) + "."];
                }

                Validation.ThrowIf(errors);
                var book = await store.LoadAsync(caller.TenantId, ct);
                var row = new StatusRow
                {
                    Id = ids.Create(IdPrefixes.Status), TenantId = caller.TenantId, Name = name!, Category = category!, Color = reader.String("color"),
                    Position = Position(body!.Value, book.Rows.Count), ProjectId = reader.String("project_id"), SpaceId = reader.String("space_id"),
                    OwnerId = caller.Id,
                };
                db.Statuses.Add(row);
                await db.SaveChangesAsync(ct);
                return TypedResults.Created((string?)null, Dto(row));
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithTenantIdempotency().WithName("postWorkItemStatuses");

        routes.MapPatch(ItemRoute, async ([FromRoute(Name = IdName)] string id, JsonElement? body, WorkItemScope scope, WorkItemsDbContext db,
                StatusStore store, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                await store.LoadAsync(caller.TenantId, ct);
                var row = await Owned(db, caller, id, ct);
                var json = Validation.Required(body);
                var errors = new Dictionary<string, string[]>();
                var reader = new Body(json, errors);
                if (reader.Has("category") && reader.String("category") != row.Category)
                {
                    errors["category"] = ["The category of a status cannot be changed."];
                }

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

                Validation.ThrowIf(errors);
                if (reader.Has("color"))
                {
                    row.Color = reader.String("color");
                }

                if (json.TryGetProperty("position", out var position) && position.TryGetInt32(out var value))
                {
                    row.Position = value;
                }

                await db.SaveChangesAsync(ct);
                return TypedResults.Ok(Dto(row));
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithName("patchWorkItemStatuses");

        routes.MapDelete(ItemRoute, async ([FromRoute(Name = IdName)] string id, WorkItemScope scope, WorkItemsDbContext db, StatusStore store,
                CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var book = await store.LoadAsync(caller.TenantId, ct);
                var row = await Owned(db, caller, id, ct);
                if (row.System)
                {
                    throw Problems.Conflict("system_status", "System statuses cannot be deleted");
                }

                var fallback = book.DefaultOf(row.Category).Id;
                await db.WorkItems.Where(x => x.TenantId == caller.TenantId && x.StatusId == id).ExecuteUpdateAsync(set => set.SetProperty(x => x.StatusId, fallback), ct);
                db.Statuses.Remove(row);
                await db.SaveChangesAsync(ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithName("deleteWorkItemStatuses");
    }

    private static int Position(JsonElement body, int fallback) =>
        body.TryGetProperty("position", out var position) && position.TryGetInt32(out var value) ? value : fallback;

    /// <summary>A custom status is visible and editable by its creator only; system statuses are shared and only renamed/recolored.</summary>
    private static async Task<StatusRow> Owned(WorkItemsDbContext db, Subject caller, string id, CancellationToken ct)
    {
        var row = await db.Statuses.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id, ct);
        return row is not null && (row.System || row.OwnerId == caller.Id) ? row : throw Problems.NotFound("Status not found");
    }

    private static StatusDto Dto(StatusRow row) => new(row.Id, row.Name, row.Category, row.Color, row.Position, row.ProjectId, row.SpaceId, row.System);
}

internal sealed class SpaceEndpoints : IEndpoint
{
    private const string IdName = "space_id";
    private const string ItemRoute = Routes.Spaces + "/{" + IdName + "}";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Routes.Spaces, async (string? cursor, int? limit, WorkItemScope scope, WorkItemsDbContext db, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var page = PageRequest.Create(cursor, limit);
                var query = db.Spaces.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.OwnerId == caller.Id);
                if (page.After is { } after)
                {
                    query = query.Where(x => string.Compare(x.Id, after) > 0);
                }

                var rows = await query.OrderBy(x => x.Id).Take(page.FetchSize).ToListAsync(ct);
                return TypedResults.Ok(CursorPage.From(rows.Select(Dto).ToList(), page.Limit, x => x.Id));
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithName("getSpaces");

        routes.MapPost(Routes.Spaces, async (JsonElement? body, WorkItemScope scope, WorkItemsDbContext db, IPrefixedIdGenerator ids, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var errors = new Dictionary<string, string[]>();
                var reader = new Body(Validation.Required(body), errors);
                var name = reader.String("name")?.Trim();
                if (string.IsNullOrEmpty(name))
                {
                    errors["name"] = ["Name is required."];
                }

                Validation.ThrowIf(errors);
                var row = new SpaceRow { Id = ids.Create(IdPrefixes.Space), TenantId = caller.TenantId, OwnerId = caller.Id, Name = name!, Color = reader.String("color") };
                db.Spaces.Add(row);
                await db.SaveChangesAsync(ct);
                return TypedResults.Created((string?)null, Dto(row));
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithTenantIdempotency().WithName("postSpaces");

        routes.MapPatch(ItemRoute, async ([FromRoute(Name = IdName)] string id, JsonElement? body, WorkItemScope scope, WorkItemsDbContext db, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var row = await Owned(db, caller, id, ct);
                var errors = new Dictionary<string, string[]>();
                var reader = new Body(Validation.Required(body), errors);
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

                Validation.ThrowIf(errors);
                if (reader.Has("color"))
                {
                    row.Color = reader.String("color");
                }

                await db.SaveChangesAsync(ct);
                return TypedResults.Ok(Dto(row));
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithName("patchSpaces");

        routes.MapDelete(ItemRoute, async ([FromRoute(Name = IdName)] string id, WorkItemScope scope, WorkItemsDbContext db, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var row = await Owned(db, caller, id, ct);
                await db.WorkItems.Where(x => x.TenantId == caller.TenantId && x.SpaceId == id).ExecuteUpdateAsync(set => set.SetProperty(x => x.SpaceId, (string?)null), ct);
                db.Spaces.Remove(row);
                await db.SaveChangesAsync(ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(WorkItemPermissions.SpacesSelf).WithName("deleteSpaces");
    }

    private static async Task<SpaceRow> Owned(WorkItemsDbContext db, Subject caller, string id, CancellationToken ct) =>
        await db.Spaces.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id && x.OwnerId == caller.Id, ct)
        ?? throw Problems.NotFound("Space not found");

    private static SpaceDto Dto(SpaceRow row) => new(row.Id, row.Name, row.Color, row.OwnerId);
}

internal sealed record SpaceDto(string Id, string Name, string? Color, string OwnerId);
