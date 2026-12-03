using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Runners.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Runtime;

internal sealed class TaskPreviews(ProjectsDbContext db, StationClient station, RuntimeRunner runtime,
    IRunnerDirectory runners, IOptions<ProjectOptions> options, IPreviewUrlProvider urls, TimeProvider clock, ManagedTaskPreviews managed) : ITaskPreviewLifecycle
{
    private static readonly TimeSpan DefaultIdle = TimeSpan.FromMinutes(30);

    public async Task RegisterAsync(string tenantId, string projectId, string taskId, string worktreeId, CancellationToken ct)
    {
        await using var transaction = await LockAsync(db, projectId, ct);
        if (!await Rows(tenantId, projectId).AnyAsync(x => x.TaskId == taskId, ct))
        {
            db.TaskPreviews.Add(new() { TenantId = tenantId, ProjectId = projectId, TaskId = taskId, WorktreeId = worktreeId });
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }

    public Task<string?> WorkspaceAsync(string tenantId, string projectId, string taskId, CancellationToken ct) =>
        Rows(tenantId, projectId).Where(x => x.TaskId == taskId).Select(x => x.WorktreeId).SingleOrDefaultAsync(ct);

    public async Task<TaskPreviewStatus> GetAsync(string tenantId, string projectId, string taskId, CancellationToken ct)
    {
        var row = await Rows(tenantId, projectId).SingleOrDefaultAsync(x => x.TaskId == taskId, ct);
        if (row is null)
            return new(taskId, "unavailable", null, null, null);

        var project = await ProjectAsync(tenantId, projectId, ct);
        var now = clock.GetUtcNow();
        if (IsLive(row) && (row.LastActiveAt is null || now - row.LastActiveAt > TimeSpan.FromSeconds(30)))
        {
            await Rows(tenantId, projectId).Where(x => x.TaskId == taskId && (x.State == RuntimeStates.Starting || x.State == RuntimeStates.Running))
                .ExecuteUpdateAsync(update => update.SetProperty(x => x.SleepDueAt, now + Idle(project)).SetProperty(x => x.LastActiveAt, now), ct);
        }
        return View(row, project);
    }

    public async Task<TaskPreviewStatus> SetOpenAsync(string tenantId, string projectId, string taskId, bool open, CancellationToken ct)
    {
        await using var transaction = await LockAsync(db, projectId, ct);
        var project = await ProjectAsync(tenantId, projectId, ct);
        var row = await Rows(tenantId, projectId).AsTracking().SingleOrDefaultAsync(x => x.TaskId == taskId, ct)
            ?? throw Problems.Conflict("task_preview_unavailable", "The task has no worktree yet");

        if (open && !IsLive(row))
            await WakeAsync(row, project, ct);
        else if (!open && row.State != RuntimeStates.Sleeping)
            await SleepAsync(row, project, remove: false, ct);

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return View(row, project);
    }

    public async Task RemoveAsync(string tenantId, string projectId, string taskId, CancellationToken ct)
    {
        await using var transaction = await LockAsync(db, projectId, ct);
        var row = await Rows(tenantId, projectId).AsTracking().SingleOrDefaultAsync(x => x.TaskId == taskId, ct);
        if (row is null)
            return;

        var project = await ProjectAsync(tenantId, projectId, ct);
        if (row.Port is not null)
        {
            await SleepAsync(row, project, remove: true, ct);
            try
            {
                if (project.VpsId is null)
                    await station.RunAsync(project.TenantId, project.RunnerId, "fs.delete",
                    new { worktree_id = project.Id, paths = new[] { RuntimeDirectory(row) }, recursive = true }, ct: ct);
            }
            catch (StationException exception) when (exception.Code == "not_found")
            {
                // An interrupted launch may not have written its files.
            }
        }

        await db.PortAllocations.Where(x => x.ProjectId == row.WorktreeId).ExecuteDeleteAsync(ct);
        db.TaskPreviews.Remove(row);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task MonitorAsync(string tenantId, string projectId, string taskId, CancellationToken ct)
    {
        await using var transaction = await LockAsync(db, projectId, ct);
        var row = await Rows(tenantId, projectId).AsTracking().SingleOrDefaultAsync(x => x.TaskId == taskId, ct);
        if (row is null || !IsLive(row))
            return;

        var project = await ProjectAsync(tenantId, projectId, ct);
        if (row.SleepDueAt <= clock.GetUtcNow())
        {
            await SleepAsync(row, project, remove: false, ct);
        }
        else if (project.VpsId is not null)
        {
            try
            {
                await managed.MonitorAsync(row, project, ct);
            }
            catch (StationException error)
            {
                row.DetailJson = (RuntimeDetail.Parse(row.DetailJson) with { ErrorCode = error.Code, Message = error.Message }).ToJson();
            }
        }
        else
        {
            var services = await ServicesAsync(project.Id, ct);
            var plan = Plan(row, project, services);
            var (state, detail) = await runtime.InspectAsync(project, project.Id, Compose(row), plan, row.State,
                RuntimeDetail.Parse(row.DetailJson), false, ComposeFile(row), ct);
            row.State = state;
            row.DetailJson = detail.ToJson();
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private async Task WakeAsync(TaskPreviewRow row, ProjectRow project, CancellationToken ct)
    {
        if (project.VpsId is not null)
        {
            try
            {
                await managed.StartAsync(row, project, ct);
                row.LastActiveAt = clock.GetUtcNow();
                row.SleepDueAt = row.LastActiveAt + Idle(project);
            }
            catch (StationException error)
            {
                row.State = RuntimeStates.Crashed;
                row.DetailJson = (RuntimeDetail.Parse(row.DetailJson) with { ErrorCode = error.Code, Message = error.Message }).ToJson();
            }
            return;
        }

        var runner = (await runners.ListAsync(project.TenantId, ct)).FirstOrDefault(x => x.Id == project.RunnerId);
        if (runner is not { Online: true })
            throw Problems.Conflict("runner_offline", "The project's station is offline");

        var firstStart = row.Port is null;
        row.Port ??= await PortAllocator.AllocateAsync(db, project.RunnerId, row.WorktreeId, null, ct);
        row.DatabaseMode ??= project.TaskPreviewDb;
        var services = await ServicesAsync(project.Id, ct);
        var plan = Plan(row, project, services);
        if (plan.Problems.Count > 0)
            throw new ProblemException(422, plan.Problems[0].Code, "This task preview cannot run yet", plan.Problems[0].Message);

        var startupMemory = row.DatabaseMode == TaskPreviewDatabases.Shared
            ? ComposeGenerator.Build(services, row.Port!.Value, task: true).EstimateMb : plan.EstimateMb;
        var starting = await db.TaskPreviews.AsNoTracking()
            .Where(x => x.TaskId != row.TaskId && x.State == RuntimeStates.Starting &&
                db.Projects.Any(p => p.Id == x.ProjectId && p.RunnerId == project.RunnerId))
            .Select(x => x.DetailJson).ToListAsync(ct);
        var estimated = startupMemory + starting.Sum(x => RuntimeDetail.Parse(x).MemEstimateMb ?? 0);
        if (MemoryGuard.Shortfall(estimated, runner.MemTotalBytes, runner.MemUsedBytes, 0, options.Value.MemoryReserveMb) is { } shortfall)
            throw Problems.Conflict("insufficient_memory", "Not enough free memory on this server",
                $"The starting previews need about {shortfall.NeededMb} MB but only {shortfall.FreeMb} MB is free.");

        if (row.DatabaseMode == TaskPreviewDatabases.Copy && firstStart)
            await CopyDatabasesAsync(row, project, services, ct);

        try
        {
            if (row.DatabaseMode == TaskPreviewDatabases.Shared)
                await StartSharedDatabasesAsync(project, services, ct);
            row.DetailJson = (await runtime.StartAsync(project, row.WorktreeId, Compose(row), plan, RuntimeDirectory(row), ct)).ToJson();
            row.State = RuntimeStates.Starting;
            row.LastActiveAt = clock.GetUtcNow();
            row.SleepDueAt = row.LastActiveAt + Idle(project);
        }
        catch (StationException exception)
        {
            row.State = RuntimeStates.Crashed;
            row.DetailJson = new RuntimeDetail { Message = exception.Message, ErrorCode = exception.Code }.ToJson();
        }
    }

    private async Task StartSharedDatabasesAsync(ProjectRow project, IReadOnlyList<Detection.ServiceDto> services, CancellationToken ct)
    {
        var plan = ComposeGenerator.Build(services, project.Port);
        var databases = plan.Services.Where(x => !x.IsApp).Select(x => x.Name).ToArray();
        if (databases.Length == 0)
            return;

        await station.RunAsync(project.TenantId, project.RunnerId, "exec.run",
            new { worktree_id = project.Id, command = "test ! -L .aihub && mkdir -p .aihub && printf '*\\n' > .aihub/.gitignore" }, ct: ct);
        await station.RunAsync(project.TenantId, project.RunnerId, "fs.write",
            new { worktree_id = project.Id, path = ComposeGenerator.SharedDatabaseFilePath, content = plan.Yaml }, ct: ct);
        var seconds = options.Value.RuntimeUpTimeoutSeconds;
        await station.RunAsync(project.TenantId, project.RunnerId, "docker.compose.up",
            new { project = ProjectRuntimeNames.ComposeProject(project.Id), worktree_id = project.Id,
                file = ComposeGenerator.SharedDatabaseFilePath, services = databases, wait = true, timeout_s = seconds },
            TimeSpan.FromSeconds(seconds), ct: ct);
    }

    private async Task CopyDatabasesAsync(TaskPreviewRow row, ProjectRow project, IReadOnlyList<Detection.ServiceDto> services, CancellationToken ct)
    {
        var volumes = ComposeGenerator.Build(services, project.Port).DatabaseVolumes;
        if (volumes.Count == 0)
            return;
        try
        {
            await station.RunAsync(project.TenantId, project.RunnerId, "docker.preview.copy-volumes",
                new { project = ProjectRuntimeNames.ComposeProject(project.Id), target_project = Compose(row), volumes_to_copy = volumes, timeout_s = 120 },
                TimeSpan.FromSeconds(125), ct: ct);
        }
        catch (StationException exception) when (exception.Code == "preview_db_in_use")
        {
            throw Problems.Conflict(exception.Code, "Sleep the base preview and its shared task previews before copying database data");
        }
        catch (StationException exception)
        {
            throw Problems.Conflict(exception.Code, "Could not copy the preview database", exception.Message);
        }
    }

    private async Task SleepAsync(TaskPreviewRow row, ProjectRow project, bool remove, CancellationToken ct)
    {
        if (project.VpsId is not null)
        {
            await managed.StopAsync(row, project, remove, ct);
            row.State = RuntimeStates.Sleeping;
            row.SleepDueAt = null;
            return;
        }

        try
        {
            await station.RunAsync(project.TenantId, project.RunnerId, "docker.compose.down",
                new { project = Compose(row), worktree_id = project.Id, file = ComposeFile(row), volumes = remove, optional_file = true, timeout_s = 120 },
                TimeSpan.FromSeconds(130), ct: ct);
        }
        catch (StationException exception) when (exception.Code == "not_found" && RuntimeDetail.Parse(row.DetailJson).ErrorCode is not null)
        {
            // Provisioning failed before the compose file was written.
        }
        catch (StationException exception)
        {
            throw Problems.Conflict(exception.Code, "Could not stop the task preview", exception.Message);
        }
        if (row.DatabaseMode == TaskPreviewDatabases.Shared && !PreviewUrls.IsLive(project) &&
            !await Rows(row.TenantId, row.ProjectId).AnyAsync(x => x.TaskId != row.TaskId &&
                x.DatabaseMode == TaskPreviewDatabases.Shared && x.State != RuntimeStates.Sleeping, ct))
        {
            var dbPlan = ComposeGenerator.Build(await ServicesAsync(project.Id, ct), project.Port);
            var databases = dbPlan.Services.Where(x => !x.IsApp).Select(x => x.Name).ToArray();
            if (databases.Length > 0)
                await station.RunAsync(project.TenantId, project.RunnerId, "docker.compose.action",
                    new { project = ProjectRuntimeNames.ComposeProject(project.Id), worktree_id = project.Id,
                        file = ComposeGenerator.SharedDatabaseFilePath, services = databases, action = "stop", optional_file = true },
                    ct: ct);
        }
        row.State = RuntimeStates.Sleeping;
        row.SleepDueAt = null;
        row.DetailJson = "{}";
    }

    internal static async Task<IDbContextTransaction> LockAsync(ProjectsDbContext db, string projectId, CancellationToken ct)
    {
        var transaction = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({"preview:" + projectId}))", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    private IQueryable<TaskPreviewRow> Rows(string tenant, string project) =>
        db.TaskPreviews.AsNoTracking().Where(x => x.TenantId == tenant && x.ProjectId == project);

    private Task<ProjectRow> ProjectAsync(string tenant, string project, CancellationToken ct) =>
        db.Projects.AsNoTracking().SingleAsync(x => x.TenantId == tenant && x.Id == project, ct);

    private async Task<IReadOnlyList<Detection.ServiceDto>> ServicesAsync(string project, CancellationToken ct) =>
        await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == project, ct) is { } detection
            ? ProjectView.ServicesOf(detection) : [];

    private static ComposePlan Plan(TaskPreviewRow row, ProjectRow project, IReadOnlyList<Detection.ServiceDto> services) =>
        ComposeGenerator.Build(services, row.Port!.Value, task: true,
            sharedNetwork: row.DatabaseMode == TaskPreviewDatabases.Shared && services.Any(x => x.Enabled && x.Kind == Detection.ServiceKinds.Service)
                ? ProjectRuntimeNames.ComposeProject(project.Id) + "_default" : null,
            runtimeDirectory: RuntimeDirectory(row), worktreeMount: "../" + row.WorktreeId);

    private TaskPreviewStatus View(TaskPreviewRow row, ProjectRow project)
    {
        var detail = RuntimeDetail.Parse(row.DetailJson);
        var url = IsLive(row) && row.Port is { } port
            ? urls.UrlFor(new ProjectRow { Id = row.WorktreeId, TenantId = project.TenantId, Name = row.WorktreeId, Engine = project.Engine,
                RunnerId = project.RunnerId, SourceKind = project.SourceKind, Status = project.Status, ProfileStatus = project.ProfileStatus,
                Port = port, RuntimeState = row.State, VpsId = project.VpsId }) : null;
        return new(row.TaskId, row.State, url, detail.Message, detail.ErrorCode, row.WorktreeId);
    }

    internal static string RuntimeDirectory(TaskPreviewRow row) => ".aihub/task-previews/" + row.TaskId;
    private static string ComposeFile(TaskPreviewRow row) => RuntimeDirectory(row) + "/docker-compose.yml";
    private static string Compose(TaskPreviewRow row) => ProjectRuntimeNames.ComposeProject(row.WorktreeId);
    private static bool IsLive(TaskPreviewRow row) => row.State is RuntimeStates.Starting or RuntimeStates.Running;
    private static TimeSpan Idle(ProjectRow row) => RuntimeRunner.TryDuration(row.SleepAfter) ?? DefaultIdle;
}
