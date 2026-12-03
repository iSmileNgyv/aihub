using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tasks.Api.Features.Artifacts;

internal sealed class ArtifactEndpoints : IEndpoint
{
    private const string InternalDirectory = ".aihub";
    private const string DiffMediaType = "text/x-diff";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(TaskRoutes.Item + "/files", FilesAsync)
            .RequireTaskPermission(TaskPermissions.ReadFiles).WithName("getTasksFiles");
        routes.MapGet(TaskRoutes.Item + "/files/diff", DiffAsync)
            .RequireTaskPermission(TaskPermissions.ReadFiles).WithName("getTasksFilesDiff");
        routes.MapGet(TaskRoutes.Item + "/tests", TestsAsync)
            .RequireTaskPermission(TaskPermissions.ReadFiles).WithName("getTasksTests");
    }

    private static async Task<IResult> FilesAsync([FromRoute(Name = TaskRoutes.Id)] string id,
        TaskAccess access, TasksDbContext db, CancellationToken ct)
    {
        var task = await access.GetAsync(id, ct);
        var files = await db.Files.AsNoTracking().Where(row => row.TaskId == id && row.Path != InternalDirectory && !row.Path.StartsWith(InternalDirectory + "/")
            && (row.OldPath == null || row.OldPath != InternalDirectory && !row.OldPath.StartsWith(InternalDirectory + "/"))).OrderBy(row => row.Path)
            .Select(row => new { row.Path, row.OldPath, row.Change, row.Additions, row.Deletions, row.Binary }).ToListAsync(ct);
        return TypedResults.Ok(new
        {
            BaseRef = task.BaseRef ?? string.Empty,
            task.HeadRef,
            Files = files,
            Totals = new { Additions = files.Sum(row => (long)row.Additions), Deletions = files.Sum(row => (long)row.Deletions), Files = files.Count },
        });
    }

    private static async Task<IResult> DiffAsync([FromRoute(Name = TaskRoutes.Id)] string id, string path,
        HttpRequest request, TaskAccess access, TasksDbContext db, CancellationToken ct)
    {
        await access.GetAsync(id, ct);
        if (string.IsNullOrWhiteSpace(path))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["path"] = ["A file path is required."] });
        }

        var row = await db.Files.AsNoTracking().SingleOrDefaultAsync(file => file.TaskId == id && file.Path == path && file.Path != InternalDirectory && !file.Path.StartsWith(InternalDirectory + "/")
            && (file.OldPath == null || file.OldPath != InternalDirectory && !file.OldPath.StartsWith(InternalDirectory + "/")), ct);
        return request.GetTypedHeaders().Accept?.Any(item => item.Quality != 0 && item.MediaType == DiffMediaType) == true
            ? TypedResults.Text(row?.UnifiedDiff ?? string.Empty, DiffMediaType)
            : row?.Diff is { } diff
                ? TypedResults.Ok(JsonSerializer.Deserialize<JsonElement>(diff))
                : TypedResults.Ok(new { Path = path, Hunks = Array.Empty<object>(), Truncated = false });
    }

    private static async Task<IResult> TestsAsync([FromRoute(Name = TaskRoutes.Id)] string id, string? cursor, int? limit,
        TaskAccess access, TasksDbContext db, CancellationToken ct)
    {
        await access.GetAsync(id, ct);
        var page = PageRequest.Create(cursor, limit);
        var rows = await db.Tests.AsNoTracking().Where(row => row.TaskId == id
                && (page.After == null || string.Compare(row.Id, page.After) < 0))
            .OrderByDescending(row => row.Id).Take(page.FetchSize).ToListAsync(ct);
        var result = CursorPage.From(rows, page.Limit, row => row.Id);
        return TypedResults.Ok(new CursorPage<JsonElement>(
            result.Items.Select(row => JsonSerializer.Deserialize<JsonElement>(row.Data)).ToList(), result.NextCursor));
    }
}
