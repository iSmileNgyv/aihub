using System.Security.Cryptography;
using System.Text;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Runners.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Projects.Runtime;

internal sealed record ArtifactRelease(string Path);
internal sealed record ArtifactFile(string Content, string Sha256);
internal sealed record ArtifactEdit(string Path, string Content, string ExpectedSha256);

internal sealed class ProjectArtifactEndpoints : IEndpoint
{
    private const string Artifacts = ProjectRoutes.Item + "/artifacts";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPut(Artifacts, async (HttpRequest request, [FromRoute(Name = ProjectRoutes.Id)] string id, ProjectArtifacts artifacts,
            CancellationToken ct) => TypedResults.Ok(await artifacts.DeployAsync(id, request, ct)))
            .RequirePermission(ProjectPermissions.Runtime, ProjectRoutes.ResourceAsync).WithoutIdempotency()
            .WithName("deployProjectArtifact").WithTags(ProjectsModule.Tag);
        routes.MapPost(Artifacts + "/rollback", async ([FromRoute(Name = ProjectRoutes.Id)] string id, ProjectArtifacts artifacts,
            CancellationToken ct) => TypedResults.Ok(await artifacts.RollbackAsync(id, ct)))
            .RequirePermission(ProjectPermissions.Runtime, ProjectRoutes.ResourceAsync).WithoutIdempotency()
            .WithName("rollbackProjectArtifact").WithTags(ProjectsModule.Tag);
        routes.MapGet(Artifacts + "/files", async ([FromRoute(Name = ProjectRoutes.Id)] string id, string path, ProjectArtifacts artifacts,
            CancellationToken ct) => TypedResults.Ok(await artifacts.ReadAsync(id, path, ct)))
            .RequirePermission(ProjectPermissions.Runtime, ProjectRoutes.ResourceAsync)
            .WithName("readProjectArtifactFile").WithTags(ProjectsModule.Tag);
        routes.MapPut(Artifacts + "/files", async ([FromRoute(Name = ProjectRoutes.Id)] string id, ArtifactEdit edit, ProjectArtifacts artifacts,
            CancellationToken ct) => TypedResults.Ok(await artifacts.EditAsync(id, edit, ct)))
            .RequirePermission(ProjectPermissions.Runtime, ProjectRoutes.ResourceAsync).WithoutIdempotency()
            .WithName("editProjectArtifactFile").WithTags(ProjectsModule.Tag);
    }
}

internal sealed class ProjectArtifacts(ProjectsDbContext db, ProjectScope scope, RuntimePlacement placement,
    IRunnerDirectory runners, RuntimeTransfers transfers, StationClient station)
{
    public const int MaxUploadBytes = 24 * 1024 * 1024;
    private const int MaxTextBytes = 128 * 1024;

    public Task<ArtifactRelease> DeployAsync(string id, HttpRequest request, CancellationToken ct)
    {
        if (request.ContentType != "application/zip" || request.ContentLength is not (> 0 and <= MaxUploadBytes))
            throw Problems.BadRequest("invalid_artifact", "Upload a ZIP archive of at most 24 MiB");

        if (request.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxUploadBytes;

        return transfers.UseAsync(async transfer =>
        {
            await using (var file = File.Open(transfer.Path, FileMode.Truncate, FileAccess.Write, FileShare.None))
                await request.Body.CopyToAsync(file, ct);
            return await ReleaseAsync(id, transfer, ct);
        });
    }

    public Task<ArtifactRelease> RollbackAsync(string id, CancellationToken ct) => ReleaseAsync(id, null, ct);

    private async Task<ArtifactRelease> ReleaseAsync(string id, RuntimeTransfers.Transfer? transfer, CancellationToken ct)
    {
        await using var transaction = await TaskPreviews.LockAsync(db, id, ct);
        var (row, target, path) = await ResolveAsync(id, ct);
        if (transfer is not null)
        {
            if (ArtifactTextRewrite.Load(row.ArtifactTextRewriteJson) is { } rewrite)
                await rewrite.ApplyAsync(transfer.Path, ct);
            transfer.Ready = true;
        }
        var key = transfer?.ReadKey;
        try
        {
            var (_, output) = await station.RunAsync(row.TenantId, target.Id,
                key is null ? "runtime.archive.rollback" : "runtime.archive.deploy", new { worktree_id = id, target = path },
                TimeSpan.FromMinutes(3), key is null ? null : new Dictionary<string, string> { ["archive_key"] = key },
                managedProjectId: target.ProjectId, ct: ct);
            await transaction.CommitAsync(ct);
            return new ArtifactRelease(output.GetProperty("path").GetString()!);
        }
        catch (StationException error)
        {
            throw Problems.Conflict(error.Code, "The artifact could not be released", error.Message);
        }
    }

    public async Task<ArtifactFile> ReadAsync(string id, string file, CancellationToken ct)
    {
        await using var transaction = await TaskPreviews.LockAsync(db, id, ct);
        var (row, target, directory) = await ResolveAsync(id, ct);
        ValidatePath(file);
        try
        {
            var (_, output) = await station.RunAsync(row.TenantId, target.Id, "fs.read",
                new { worktree_id = id + "-artifacts", path = directory + "/" + file, length = MaxTextBytes + 1 },
                managedProjectId: target.ProjectId, ct: ct);
            if (!output.TryGetProperty("content", out var text) || text.GetString() is not { } content || Encoding.UTF8.GetByteCount(content) > MaxTextBytes)
                throw InvalidFile();
            return View(content);
        }
        catch (StationException error) when (error.Code == "not_found")
        {
            throw Problems.NotFound("Artifact file not found");
        }
        catch (StationException error)
        {
            throw Problems.Conflict(error.Code, "The artifact file could not be read", error.Message);
        }
    }

    public async Task<ArtifactFile> EditAsync(string id, ArtifactEdit edit, CancellationToken ct)
    {
        await using var transaction = await TaskPreviews.LockAsync(db, id, ct);
        var (row, target, directory) = await ResolveAsync(id, ct);
        ValidatePath(edit.Path);
        if (edit.Content is null || Encoding.UTF8.GetByteCount(edit.Content) > MaxTextBytes ||
            edit.ExpectedSha256 is not { Length: 64 } || !edit.ExpectedSha256.All(char.IsAsciiHexDigit))
            throw InvalidFile();

        try
        {
            await station.RunAsync(row.TenantId, target.Id, "fs.write", new
            {
                worktree_id = id + "-artifacts", path = directory + "/" + edit.Path,
                content = edit.Content, expected_sha256 = edit.ExpectedSha256,
            }, managedProjectId: target.ProjectId, ct: ct);
            await transaction.CommitAsync(ct);
            return View(edit.Content);
        }
        catch (StationException error)
        {
            throw Problems.Conflict(error.Code, "The artifact file could not be saved", error.Message);
        }
    }

    private async Task<(ProjectRow Row, RuntimeStation Target, string Path)> ResolveAsync(string id, CancellationToken ct)
    {
        var row = await scope.GetAsync(id, ct);
        if (row.ArtifactTargetPath is not { } path)
            throw Problems.Conflict("artifact_target_required", "Set the target directory in the project runtime settings");
        if (!await RuntimePlacement.AllowsNativeAsync(row, runners, ct))
            throw Problems.Conflict("artifact_server_required", "Choose a project server for artifacts");
        return (row, await placement.ResolveAsync(row, ct), path);
    }

    private static void ValidatePath(string? path)
    {
        if (path is null || !RepositoryRuntime.SafePath(path))
            throw InvalidFile();
    }

    private static ProblemException InvalidFile() => Problems.BadRequest("invalid_artifact_file", "Use a relative path to a UTF-8 file of at most 128 KiB");
    private static ArtifactFile View(string content) => new(content, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content))));
}
