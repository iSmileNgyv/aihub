using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Xml;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Projects.Runtime;
using AiHub.Modules.Runners.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Projects.Features.Runtime;

internal sealed class RuntimeEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(ProjectRoutes.Runtime, async ([FromRoute(Name = ProjectRoutes.Id)] string id, RuntimeActionHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(id, ct)))
            .RequirePermission(ProjectPermissions.Read, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsRuntime").WithTags(ProjectsModule.Tag);

        routes.MapPatch(ProjectRoutes.Runtime, async ([FromRoute(Name = ProjectRoutes.Id)] string id, JsonElement body, PatchRuntimeHandler handler,
                CancellationToken ct) => TypedResults.Ok(await handler.PatchAsync(id, body, ct)))
            .RequirePermission(ProjectPermissions.Runtime, ProjectRoutes.ResourceAsync)
            .WithName("patchProjectsRuntime").WithTags(ProjectsModule.Tag);

        routes.MapPost(ProjectRoutes.RuntimeActions, async ([FromRoute(Name = ProjectRoutes.Id)] string id, JsonElement body, RuntimeActionHandler handler,
                CancellationToken ct) => TypedResults.Accepted((string?)null, await handler.ApplyAsync(id, body, ct)))
            .RequirePermission(ProjectPermissions.Runtime, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsRuntimeActions").WithTags(ProjectsModule.Tag);

        routes.MapGet(ProjectRoutes.RuntimeLogs, (HttpContext http, [FromRoute(Name = ProjectRoutes.Id)] string id, RuntimeLogsHandler handler,
                CancellationToken ct, int? tail, string? service) => handler.StreamAsync(http, id, tail ?? 200, service, ct))
            .RequirePermission(ProjectPermissions.Runtime, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsRuntimeLogs").WithTags(ProjectsModule.Tag);
    }
}

/// <summary>
/// Applies <c>ProjectRuntimeInput</c>: only the fields present change; <c>null</c> clears the RAM limit and sleep timeout.
/// Moving to another server reserves a port there and clones the code again.
/// </summary>
internal sealed class PatchRuntimeHandler(
    ProjectsDbContext db, ProjectScope scope, IRunnerDirectory runners, IManagedVpsTools managedVps, TimeProvider clock, IPreviewUrlProvider previews)
{
    private const int MinRamMb = 64;

    public async Task<ProjectRuntimeView> PatchAsync(string id, JsonElement body, CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (body.ValueKind != JsonValueKind.Object)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["body"] = ["Send a JSON object."] });
        }

        var caller = await scope.CallerAsync(ct);
        await using var transaction = await TaskPreviews.LockAsync(db, id, ct);
        var row = await scope.GetAsync(caller, id, ct);
        var serverId = body.TryGetProperty("server_id", out var server) && server.ValueKind == JsonValueKind.String ? server.GetString() : null;
        int? port = null;
        if (body.TryGetProperty("port", out var portElement))
        {
            if (portElement.ValueKind == JsonValueKind.Number && portElement.TryGetInt32(out var value) && value is > 0 and <= PortAllocator.MaxPort)
            {
                port = value;
            }
            else
            {
                errors["port"] = ["Port must be between 1 and 65535."];
            }
        }

        if (body.TryGetProperty("ram_limit_mb", out var ram))
        {
            if (ram.ValueKind == JsonValueKind.Null)
            {
                row.RamLimitMb = null;
            }
            else if (ram.ValueKind == JsonValueKind.Number && ram.TryGetInt32(out var mb) && mb >= MinRamMb)
            {
                row.RamLimitMb = mb;
            }
            else
            {
                errors["ram_limit_mb"] = [$"RAM limit must be at least {MinRamMb} MB or null."];
            }
        }

        if (body.TryGetProperty("sleep_after", out var sleep))
        {
            if (sleep.ValueKind == JsonValueKind.Null)
            {
                row.SleepAfter = null;
            }
            else if (sleep.ValueKind == JsonValueKind.String && IsDuration(sleep.GetString()))
            {
                row.SleepAfter = sleep.GetString();
            }
            else
            {
                errors["sleep_after"] = ["Use an ISO 8601 duration such as PT30M, or null."];
            }
        }

        if (body.TryGetProperty("task_preview_db", out var database))
        {
            if (database.ValueKind == JsonValueKind.String && database.GetString() is TaskPreviewDatabases.Shared or TaskPreviewDatabases.Copy)
                row.TaskPreviewDb = database.GetString()!;
            else
                errors["task_preview_db"] = ["Use shared or copy."];
        }

        var vpsId = row.VpsId;
        if (body.TryGetProperty("vps_id", out var vps))
        {
            if (vps.ValueKind == JsonValueKind.Null)
            {
                vpsId = null;
            }
            else if (vps.ValueKind == JsonValueKind.String && vps.GetString() is { Length: > 0 and <= 100 } selected
                && await managedVps.IsSelectableAsync(caller.TenantId, selected, ct))
            {
                vpsId = selected;
            }
            else
            {
                errors["vps_id"] = ["Choose one of your servers."];
            }
        }

        if (serverId is not null || vpsId != row.VpsId)
        {
            var stations = (await runners.ListAsync(caller.TenantId, ct))
                .Where(x => x.Kind == "station" && x.PlatformManaged == (vpsId is not null)).ToList();
            if (serverId is null)
            {
                serverId = stations.Find(x => x.Id == row.RunnerId)?.Id
                    ?? stations.OrderByDescending(x => x.Online).FirstOrDefault()?.Id;
            }
            if (!stations.Exists(x => x.Id == serverId))
            {
                errors["server_id"] = [vpsId is null ? "Choose one of your servers." : "A platform execution station is required."];
            }
        }

        if (body.TryGetProperty("artifact_target_path", out var artifact))
        {
            if (artifact.ValueKind == JsonValueKind.Null)
                row.ArtifactTargetPath = null;
            else if (artifact.ValueKind == JsonValueKind.String && artifact.GetString() is { } path && RepositoryRuntime.SafePath(path))
                row.ArtifactTargetPath = path;
            else
                errors["artifact_target_path"] = ["Use a relative directory such as releases/site."];
        }

        if (body.TryGetProperty("artifact_text_rewrite", out var update))
        {
            if (ArtifactTextRewrite.TryParse(update, out var rewrite))
                row.ArtifactTextRewriteJson = rewrite is null ? null : JsonSerializer.Serialize(rewrite, DetectionJson.Options);
            else
                errors["artifact_text_rewrite"] = ["Provide an archive path, text to find, and replacement text."];
        }

        if (body.TryGetProperty("preview_address", out var address))
        {
            if (address.ValueKind == JsonValueKind.Null)
                row.PreviewAddress = null;
            else if (address.ValueKind == JsonValueKind.String && PreviewUrls.TryAddress(address.GetString(), out var previewAddress))
                row.PreviewAddress = previewAddress;
            else
                errors["preview_address"] = ["Provide an HTTPS preview URL."];
        }

        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }

        var runtimeMoving = row.VpsId != vpsId;
        var moving0 = serverId is not null && serverId != row.RunnerId;
        if ((moving0 || runtimeMoving) && await db.TaskPreviews.AnyAsync(x => x.ProjectId == id, ct))
            throw Problems.Conflict("task_workspaces_active", "Close the project's task workspaces before moving it");

        if (moving0 && row.PreviewTaskId is not null)
        {
            throw ProjectPreview.LegacyCheckoutInUse();
        }

        if ((moving0 || runtimeMoving || (port is not null && port != row.Port)) &&
            (row.RuntimeWork is not null || row.RuntimeState is not RuntimeStates.Stopped))
        {
            throw Problems.Conflict("runtime_active", "Stop the project first", "Moving a project or changing its port needs it stopped or asleep.");
        }

        row.VpsId = vpsId;
        var moving = serverId is not null && serverId != row.RunnerId;
        if (moving)
        {
            row.RunnerId = serverId!;
            row.PreviewRef = null;
            row.Status = ProjectStatuses.Cloning;
            row.Work = ProjectWork.Provision;
            row.Attempts = 0;
            row.LeaseUntil = null;
        }

        if (moving || port is not null)
        {
            var allocated = await PortAllocator.AllocateAsync(db, row.RunnerId, row.Id, port, ct)
                ?? throw Problems.Conflict("port_in_use", "That port is already used by another project on this server.");
            row.Port = allocated;
        }

        if (body.TryGetProperty("sleep_after", out _))
        {
            row.SleepDueAt = row.RuntimeState == RuntimeStates.Running && RuntimeRunner.TryDuration(row.SleepAfter) is { } after
                ? clock.GetUtcNow() + after : null;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ProjectView.RuntimeOf(row, previews, await scope.CanSeePreviewTaskAsync(caller, row, ct));
    }

    private static bool IsDuration(string? value)
    {
        try
        {
            return !string.IsNullOrEmpty(value) && value.StartsWith('P') && XmlConvert.ToTimeSpan(value) > TimeSpan.Zero;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
