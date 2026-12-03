using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;

namespace AiHub.Modules.Runners.Features.ServerInspection;

internal sealed class ServerInspectionEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(RunnerRoutes.Item + "/files", async (
                string runner_id, string path, bool? stat, bool? hidden, string? cursor, int? limit,
                ServerInspection inspection, CancellationToken ct) =>
                TypedResults.Ok(await inspection.FilesAsync(runner_id, path, stat == true, hidden == true, PageRequest.Create(cursor, limit), ct)))
            .RequirePermission(RunnerPermissions.FilesRead)
            .WithName("getRunnersFiles").WithTags(RunnersModule.Tag);

        routes.MapGet(RunnerRoutes.Item + "/files/content", async (
                string runner_id, string path, ServerInspection inspection, CancellationToken ct) =>
            {
                var bytes = await inspection.ReadAsync(runner_id, path, ct);
                var tag = new EntityTagHeaderValue("\"" + Convert.ToHexStringLower(SHA256.HashData(bytes)) + "\"");
                return Results.File(bytes, "text/plain; charset=utf-8", enableRangeProcessing: true, entityTag: tag);
            })
            .RequirePermission(RunnerPermissions.FilesRead)
            .WithName("getRunnersFilesContent").WithTags(RunnersModule.Tag);

        routes.MapGet(RunnerRoutes.Item + "/docker/containers", async (
                string runner_id, bool? all, string? compose_project,
                ServerInspection inspection, CancellationToken ct) =>
                TypedResults.Ok(await inspection.ContainersAsync(runner_id, all == true, compose_project, ct)))
            .RequirePermission(RunnerPermissions.DockerRead)
            .WithName("getRunnersDockerContainers").WithTags(RunnersModule.Tag);
    }
}

internal sealed record FileEntry(string Path, string Name, string Kind, long? Size = null, string? Mime = null);

internal sealed record FileListing(string Path, IReadOnlyList<FileEntry> Entries, string? NextCursor);

internal sealed class ServerInspection(
    ICurrentTenant currentTenant, IProjectDirectory projects, IRunnerJobDispatcher jobs, RunnerConnections connections, RunnerAccess access)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly FileExtensionContentTypeProvider ContentTypes = new();
    private const int InlineLimit = 256 * 1024;

    public async Task<FileListing> FilesAsync(string runner, string path, bool stat, bool hidden, PageRequest page, CancellationToken ct)
    {
        var parts = Parts(path);
        var (tenant, workspaces) = await WorkspacesAsync(runner, ct);
        var absolute = "/" + string.Join('/', parts);
        if (parts.Length == 0)
        {
            return stat ? new(absolute, [new("/", "/", "dir")], null)
                : Page(absolute, workspaces.Select(project => new FileEntry("/" + project.WorktreeId, project.Name, "dir")), page);
        }

        var workspace = workspaces.SingleOrDefault(project => project.WorktreeId == parts[0])
            ?? throw Problems.NotFound("Workspace not found");
        if (parts.Skip(1).Any(part => Protected(part) || (!hidden && part.StartsWith('.'))))
            throw Problems.NotFound("File not found");

        var root = "/" + workspace.WorktreeId;
        if (stat && parts.Length == 1)
            return new(absolute, [new(root, workspace.Name, "dir")], null);

        var relative = string.Join('/', parts.Skip(1));
        var directory = stat ? string.Join('/', parts.Skip(1).SkipLast(1)) : relative;
        var entries = await EntriesAsync(tenant, runner, workspace.WorktreeId, directory, hidden, ct);
        if (stat)
        {
            var entry = entries.SingleOrDefault(entry => entry.Path == absolute) ?? throw Problems.NotFound("File not found");
            return new(absolute, [entry], null);
        }

        return Page(absolute, entries, page);
    }

    public async Task<byte[]> ReadAsync(string runner, string path, CancellationToken ct)
    {
        var parts = Parts(path);
        var (tenant, workspaces) = await WorkspacesAsync(runner, ct);
        if (parts.Length < 2 || !workspaces.Any(project => project.WorktreeId == parts[0]))
            throw Problems.NotFound("File not found");

        var relative = "";
        for (var index = 1; index < parts.Length; index++)
        {
            var entries = await EntriesAsync(tenant, runner, parts[0], relative, false, ct, includeDotfiles: true);
            var file = index == parts.Length - 1;
            var entry = entries.SingleOrDefault(entry => entry.Name == parts[index] && entry.Kind == (file ? "file" : "dir"))
                ?? throw Problems.NotFound("File not found");
            if (file && entry.Size > InlineLimit)
                throw Problems.BadRequest("file_too_large", "The file exceeds the inline preview limit of 256 KiB.");
            relative = relative.Length == 0 ? entry.Name : relative + "/" + entry.Name;
        }

        var output = await RunAsync(tenant, runner, "fs.read", new { worktree_id = parts[0], path = relative, length = InlineLimit + 1 }, ct);
        if (!output.TryGetProperty("content", out var content) || content.GetString() is not { } text)
            throw Problems.BadRequest("file_not_inline", "Only small UTF-8 files can be previewed.");
        return Encoding.UTF8.GetBytes(text);
    }

    private async Task<IReadOnlyList<FileEntry>> EntriesAsync(string tenant, string runner, string worktree, string path, bool hidden, CancellationToken ct, bool includeDotfiles = false)
    {
        var tree = await RunAsync(tenant, runner, "fs.tree", new
        {
            worktree_id = worktree, path = path.Length == 0 ? "." : path, depth = 1, ignore_gitignored = !hidden,
        }, ct);
        return tree.GetProperty("entries").EnumerateArray().Select(entry =>
        {
            var child = entry.GetProperty("path").GetString()!;
            var name = child.Split('/')[^1];
            var kind = entry.GetProperty("kind").GetString()!;
            return !Visible(name, kind, hidden, includeDotfiles)
                ? null : new FileEntry("/" + worktree + "/" + child, name, kind == "directory" ? "dir" : kind,
                    entry.GetProperty("size").GetInt64(), kind == "file" && ContentTypes.TryGetContentType(name, out var mime) ? mime : null);
        }).OfType<FileEntry>().ToArray();
    }

    public async Task<JsonElement[]> ContainersAsync(string runner, bool all, string? compose, CancellationToken ct)
    {
        var (tenant, workspaces) = await WorkspacesAsync(runner, ct);
        var allowed = workspaces.Select(project => ProjectRuntimeNames.ComposeProject(project.Id)).ToHashSet(StringComparer.Ordinal);
        if (compose is not null && !allowed.Contains(compose)) return [];

        var containers = new List<JsonElement>();
        foreach (var name in compose is null ? allowed : [compose])
        {
            var output = await RunAsync(tenant, runner, "docker.ps", new { all, compose_project = name }, ct);
            containers.AddRange(output.GetProperty("containers").EnumerateArray()
                .Where(container => container.TryGetProperty("compose_project", out var label) && label.GetString() == name)
                .Select(container => container.Clone()));
        }

        return containers.ToArray();
    }

    private async Task<(string Tenant, IReadOnlyList<ProjectExecutionInfo> Workspaces)> WorkspacesAsync(string runner, CancellationToken ct)
    {
        var tenant = (await currentTenant.GetAsync(ct)).TenantId;
        var row = await access.GetAsync(tenant, runner, ct);
        if (row.RevokedAt is not null) throw Problems.NotFound("Runner not found");

        return (tenant, await projects.ListByRunnerAsync(tenant, runner, ct));
    }

    private async Task<JsonElement> RunAsync(string tenant, string runner, string tool, object input, CancellationToken ct)
    {
        if (!connections.IsOnline(runner)) throw Problems.Conflict("runner_offline", "The runner is offline.");
        var job = await jobs.DispatchAsync(new(tenant, runner, tool, JsonSerializer.SerializeToElement(input), Timeout: Timeout), ct);
        var result = await jobs.WaitAsync(tenant, job.Id, Timeout, ct);
        if (result.Error?.Code == "not_found") throw Problems.NotFound("File not found");
        return result.Status == RunnerJobStatus.Succeeded && result.Output is { } output
            ? output : throw Problems.Conflict("runner_read_failed", result.Error?.Message ?? "The runner did not return data.");
    }

    internal static bool Visible(string name, string? kind, bool hidden, bool includeDotfiles) =>
        !Protected(name) && kind is "directory" or "file" or "symlink" && (hidden || includeDotfiles || !name.StartsWith('.'));

    private static bool Protected(string name) => name is ".aihub" or ".git" or ".vcs";

    private static string[] Parts(string path)
    {
        var parts = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 16 || parts.Any(part => part is "." or ".." || part.Contains('\\') || part.Contains('\0')))
            throw Problems.BadRequest("invalid_path", "Path must stay inside the project workspace.");
        return parts;
    }

    private static FileListing Page(string path, IEnumerable<FileEntry> entries, PageRequest request)
    {
        var fetched = entries.Where(entry => string.CompareOrdinal(entry.Path, request.After) > 0)
            .OrderBy(entry => entry.Path, StringComparer.Ordinal).Take(request.FetchSize).ToArray();
        var page = CursorPage.From(fetched, request.Limit, entry => entry.Path);
        return new(path, page.Items, page.NextCursor);
    }
}
