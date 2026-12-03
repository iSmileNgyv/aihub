using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>Distinct Compose runtimes for registered task worktrees on a managed VPS.</summary>
internal sealed class ManagedTaskPreviews(
    ProjectsDbContext db, RuntimePlacement placement, RuntimeRunner runtime, StationClient station, IPluginHooks hooks,
    IOptions<ProjectOptions> options, TimeProvider clock, ITaskActorDirectory taskActors)
{
    private const string TaskComposeFile = ".aihub/task-compose.yml";
    private static readonly ComposePlan Native = new("", [], [], 0, [], []);

    public async Task StartAsync(TaskPreviewRow preview, ProjectRow project, CancellationToken ct)
    {
        var actor = await taskActors.GetCreatorAsync(project.TenantId, project.Id, preview.TaskId, ct);
        var readiness = await hooks.DispatchAsync(new HookRequest(project.TenantId, project.Id, HookEvents.TaskPreviewBefore,
            JsonSerializer.SerializeToElement(new { task_id = preview.TaskId, status = actor?.Succeeded == true ? "succeeded" : "pending" }),
            UserId: actor?.UserId), ct);
        if (!readiness.IsAllowed)
            throw Problems.Conflict("plugin_denied", "A plugin blocked this preview", readiness.Reason);

        var target = await placement.ResolveAsync(project, ct);
        var config = await RepositoryRuntime.ReadAsync(project, station, ct);
        if (config?.TaskFile is null)
            throw Problems.Conflict("task_compose_required", "Set compose.task_file in the project profile to open a VPS task preview");

        var mode = preview.DatabaseMode ??= project.TaskPreviewDb;
        if (mode == TaskPreviewDatabases.Shared && project.RuntimeState != RuntimeStates.Running)
            throw Problems.Conflict("base_preview_required", "Start the base runtime before opening a shared database preview");

        var reserved = await db.Projects.AsNoTracking().Where(row => row.TenantId == project.TenantId && row.VpsId == project.VpsId && row.ArchivedAt == null)
            .Select(row => row.Port).ToArrayAsync(ct);
        preview.Port ??= await PortAllocator.AllocateAsync(db, target.Id, preview.WorktreeId, null, reserved, ct);

        var id = preview.WorktreeId;
        var repository = new RepositoryRuntime(TaskComposeFile, [mode], [], ApplyService: config.ApplyService?.Replace("{mode}", mode, StringComparison.Ordinal), ApplyExecutable: config.ApplyExecutable);
        preview.DetailJson = new RuntimeDetail { Repository = repository }.ToJson();
        await placement.MirrorTaskAsync(project, target, id, delta: false, ct);
        await placement.CommitTaskMirrorAsync(project, id, ct);
        var (_, prepared) = await station.RunAsync(project.TenantId, target.Id, "exec.run", new
        {
            worktree_id = id, command = "test ! -L .aihub && mkdir -p .aihub", timeout_s = 15,
        }, managedProjectId: project.Id, ct: ct);
        if (prepared.TryGetProperty("exit_code", out var exit) && exit.GetInt32() != 0)
            throw new StationException("task_prepare_failed", "The task workspace could not be prepared.");

        var (_, settings) = await station.RunAsync(project.TenantId, project.RunnerId, "fs.read",
            new { worktree_id = project.Id, path = config.TaskFile }, ct: ct);
        if (!settings.TryGetProperty("content", out var text) || text.GetString() is not { } compose)
            throw new StationException("task_compose_invalid", "The task Compose file must be a UTF-8 text file.");
        await station.RunAsync(project.TenantId, target.Id, "fs.write",
            new { worktree_id = id, path = TaskComposeFile, content = compose }, managedProjectId: project.Id, ct: ct);

        await runtime.WriteEnvFileAsync(project, target, id, ComposeGenerator.EnvFilePath, new Dictionary<string, string>
        {
            ["AIHUB_PORT"] = preview.Port!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["AIHUB_TASK_DB_MODE"] = mode,
            ["AIHUB_BASE_COMPOSE_PROJECT"] = ProjectRuntimeNames.ComposeProject(project.Id),
            ["AIHUB_TASK_COMPOSE_PROJECT"] = ProjectRuntimeNames.ComposeProject(id),
        }, ct);
        var seconds = options.Value.RuntimeUpTimeoutSeconds;
        await station.RunAsync(project.TenantId, target.Id, "docker.compose.up", new
        {
            worktree_id = id, project = ProjectRuntimeNames.ComposeProject(id), file = repository.File,
            repository.Profiles, env_file = ComposeGenerator.EnvFilePath, build = true, recreate = true, timeout_s = seconds,
        }, TimeSpan.FromSeconds(seconds), managedProjectId: project.Id, ct: ct);
        preview.DetailJson = new RuntimeDetail { Repository = repository, StartedAt = clock.GetUtcNow() }.ToJson();
        preview.State = RuntimeStates.Starting;
    }

    public async Task MonitorAsync(TaskPreviewRow preview, ProjectRow project, CancellationToken ct)
    {
        var target = await placement.ResolveAsync(project, ct);
        var detail = RuntimeDetail.Parse(preview.DetailJson);
        if (detail.Repository is not { } repository)
            throw new StationException("task_compose_required", "Reopen this task preview on the VPS.");

        if (preview.State == RuntimeStates.Running)
        {
            var actor = await taskActors.GetCreatorAsync(project.TenantId, project.Id, preview.TaskId, ct);
            var apply = new List<(string Path, string Sha)>();
            var result = await placement.MirrorTaskAsync(project, target, preview.WorktreeId, delta: true, ct, async changes =>
            {
                foreach (var entry in changes.EnumerateArray())
                {
                    var path = entry.GetProperty("path").GetString()!;
                    var sha = entry.TryGetProperty("sha256", out var hash) ? hash.GetString() : null;
                    var change = entry.GetProperty("change").GetString();
                    var outcome = await hooks.DispatchAsync(new HookRequest(project.TenantId, project.Id, HookEvents.FileAfterWrite,
                        JsonSerializer.SerializeToElement(new { path, content_sha256 = sha, change, task_id = preview.TaskId,
                            worktree_id = preview.WorktreeId, preview = true, database_mode = preview.DatabaseMode }),
                        $"{preview.TaskId}:preview:{path}:{sha ?? "deleted"}", actor?.UserId), ct);
                    if (!outcome.IsAllowed)
                        throw new StationException("preview_hook_failed", outcome.Reason ?? "A preview hook could not apply the change.");

                    if (sha is not null && outcome.Results.Any(x => x.ApplyPreview))
                        apply.Add((path, sha));
                }
            });

            if (result.ValueKind == JsonValueKind.Object)
            {
                foreach (var (path, sha) in apply)
                {
                    if (repository.ApplyService is null || repository.ApplyExecutable is null)
                        throw new StationException("preview_apply_missing", "Configure the task preview apply executable.");

                    await station.RunAsync(project.TenantId, target.Id, "docker.compose.apply", new
                    {
                        worktree_id = preview.WorktreeId, project = ProjectRuntimeNames.ComposeProject(preview.WorktreeId),
                        file = repository.File, repository.Profiles, env_file = ComposeGenerator.EnvFilePath,
                        service = repository.ApplyService, executable = repository.ApplyExecutable, path, sha256 = sha, timeout_s = 30,
                    }, TimeSpan.FromSeconds(40), managedProjectId: project.Id, ct: ct);
                }
                await placement.CommitTaskMirrorAsync(project, preview.WorktreeId, ct);
            }
        }

        var (state, updated) = await runtime.InspectAsync(project, preview.WorktreeId, ProjectRuntimeNames.ComposeProject(preview.WorktreeId),
            Native, preview.State, detail with { ErrorCode = null }, withStats: false, repository.File, ct, target);
        preview.State = state;
        preview.DetailJson = updated.ToJson();
    }

    public async Task StopAsync(TaskPreviewRow preview, ProjectRow project, bool remove, CancellationToken ct)
    {
        var repository = RuntimeDetail.Parse(preview.DetailJson).Repository;
        if (repository is null)
            return;
        var target = await placement.ResolveAsync(project, ct);
        try
        {
            await station.RunAsync(project.TenantId, target.Id, remove ? "docker.compose.down" : "docker.compose.action", new
            {
                worktree_id = preview.WorktreeId, project = ProjectRuntimeNames.ComposeProject(preview.WorktreeId), file = repository.File,
                repository.Profiles, env_file = ComposeGenerator.EnvFilePath, action = "stop",
                volumes = remove, optional_file = true, timeout_s = 120,
            }, TimeSpan.FromSeconds(130), managedProjectId: project.Id, ct: ct);
        }
        catch (StationException error) when (error.Code == "not_found")
        {
            // The first copy did not finish and there is no runtime to stop.
        }
        if (remove)
            await station.RunAsync(project.TenantId, target.Id, "runtime.archive.remove_task", new { worktree_id = preview.WorktreeId },
                managedProjectId: project.Id, ct: ct);
    }
}
