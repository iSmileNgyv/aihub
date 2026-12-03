using AiHub.Modules.Projects.Contracts;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.EnvVars;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// Runs the claimed runtime action of a project on its station (compose up / stop / down) and watches starting and running projects.
/// All database writes are conditional single statements: the API can change the row at any time.
/// </summary>
internal sealed class RuntimeRunner(
    ProjectsDbContext db, StationClient station, EnvResolver env, IOptions<ProjectOptions> options, TimeProvider clock, PreviewProblems problems,
    ILogger<RuntimeRunner> logger, RuntimePlacement placement, IRunnerDirectory runners)
{
    private const int LastLineCount = 25;
    private const string PrepareRuntimeFiles = """
        set -e
        test ! -L .aihub && test ! -L .aihub/.gitignore
        mkdir -p .aihub
        printf '*\n' > .aihub/.gitignore
        exclude=$(git rev-parse --git-path info/exclude 2>/dev/null || true)
        if [ -n "$exclude" ] && [ -d "$(dirname "$exclude")" ] && [ ! -L "$exclude" ] && [ -n "$AIHUB_CACHE_EXCLUDES" ]; then
          touch "$exclude"
          while IFS= read -r pattern; do
            if ! grep -Fqx -- "$pattern" "$exclude"; then
              printf '\n%s\n' "$pattern" >> "$exclude"
            fi
          done <<EOF
        $AIHUB_CACHE_EXCLUDES
        EOF
        fi
        """;

    public async Task RunWorkAsync(ProjectRow row, CancellationToken ct)
    {
        await using var transaction = await TaskPreviews.LockAsync(db, row.Id, ct);
        var current = (await db.Projects.FromSqlInterpolated($"SELECT * FROM projects.projects WHERE id = {row.Id} FOR UPDATE")
            .AsNoTracking().ToListAsync(ct)).SingleOrDefault();
        if (current is null || current.ArchivedAt is not null || current.RuntimeWork != row.RuntimeWork ||
            current.RuntimeLeaseUntil != row.RuntimeLeaseUntil)
            return;

        row = current;
        var compose = ProjectRuntimeNames.ComposeProject(row.Id);
        var detail = RuntimeDetail.Parse(row.RuntimeDetailJson);
        var state = row.RuntimeState;
        try
        {
            var target = await placement.ResolveAsync(row, ct);
            switch (row.RuntimeWork)
            {
                case RuntimeWorks.Start:
                    detail = await UpAsync(row, target, compose, ct);
                    state = RuntimeStates.Starting;
                    break;
                case RuntimeWorks.Restart:
                    if (target.ProjectId is null && detail.Repository is null)
                        await StopAsync(row, target, compose, detail, remove: true, ct);
                    detail = await UpAsync(row, target, compose, ct);
                    state = RuntimeStates.Starting;
                    break;
                case RuntimeWorks.Sleep:
                    await StopAsync(row, target, compose, detail, remove: false, ct);
                    state = RuntimeStates.Sleeping;
                    detail = detail with { Message = null, ErrorCode = null, Services = [], MemUsedBytes = null };
                    break;
                default:
                    await StopAsync(row, target, compose, detail, remove: true, ct);
                    state = RuntimeStates.Stopped;
                    detail = detail with { Message = null, ErrorCode = null, Services = [], MemUsedBytes = null };
                    break;
            }
        }
        catch (Exception exception) when (exception is StationException or ProblemException)
        {
            var code = exception is StationException failure ? failure.Code : ((ProblemException)exception).Code;
            ProjectLog.RuntimeFailed(logger, row.Id, row.RuntimeWork ?? string.Empty, exception.Message);
            detail = detail with { Message = Truncate(exception.Message, 800), ErrorCode = code };
            state = row.RuntimeWork is RuntimeWorks.Start or RuntimeWorks.Restart ? RuntimeStates.Crashed : row.RuntimeState;
        }

        var now = clock.GetUtcNow();
        var json = detail.ToJson();
        await db.Projects.Where(x => x.Id == row.Id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.RuntimeState, state)
            .SetProperty(x => x.RuntimeDetailJson, json)
            .SetProperty(x => x.RuntimeWork, (string?)null)
            .SetProperty(x => x.RuntimeLeaseUntil, (DateTimeOffset?)null)
            .SetProperty(x => x.LastActiveAt, now)
            .SetProperty(x => x.SleepDueAt, (DateTimeOffset?)null), ct);
        await transaction.CommitAsync(ct);
    }

    private async Task<RuntimeDetail> UpAsync(ProjectRow row, RuntimeStation target, string compose, CancellationToken ct)
    {
        var detection = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == row.Id, ct);
        var services = detection is null ? [] : ProjectView.ServicesOf(detection);
        var repository = await RuntimePlacement.AllowsNativeAsync(row, runners, ct)
            ? await RepositoryRuntime.ReadAsync(row, station, ct) : null;
        var plan = ComposeGenerator.Build(services, row.Port);
        if (repository is null && plan.Problems.Count > 0)
        {
            throw new StationException(plan.Problems[0].Code, plan.Problems[0].Message);
        }

        if (target.ProjectId is not null)
            await placement.SyncAsync(row, target, ct);

        if (repository is null)
            return await StartAsync(row, row.Id, compose, plan, null, ct, target);

        await station.RunAsync(row.TenantId, target.Id, "exec.run", new
        {
            worktree_id = row.Id, command = PrepareRuntimeFiles, timeout_s = 30,
        }, ct: ct, managedProjectId: target.ProjectId);
        if (repository.Dockerfile is not null)
        {
            var port = services.FirstOrDefault(service => service.Enabled && service.Kind == ServiceKinds.App)?.Port ?? 8080;
            await station.RunAsync(row.TenantId, target.Id, "fs.write",
                new { worktree_id = row.Id, path = repository.File, content = repository.BuildYaml(row.Port, port) },
                ct: ct, managedProjectId: target.ProjectId);
        }
        await WriteEnvFileAsync(row, target, row.Id, ComposeGenerator.EnvFilePath, null, ct);
        var seconds = options.Value.RuntimeUpTimeoutSeconds;
        await station.RunAsync(row.TenantId, target.Id, "docker.compose.up", new
        {
            project = compose, worktree_id = row.Id, file = repository.File, repository.Profiles, repository.Services,
            env_file = ComposeGenerator.EnvFilePath, build = true, recreate = target.ProjectId is not null, timeout_s = seconds,
        }, TimeSpan.FromSeconds(seconds), ct: ct, managedProjectId: target.ProjectId);
        return new RuntimeDetail { Repository = repository, StartedAt = clock.GetUtcNow() };
    }

    internal async Task<RuntimeDetail> StartAsync(ProjectRow row, string worktree, string compose, ComposePlan plan, string? runtimeDirectory, CancellationToken ct, RuntimeStation? target = null)
    {
        target ??= new RuntimeStation(row.RunnerId, null);
        await station.RunAsync(row.TenantId, target.Id, "exec.run", new
        {
            worktree_id = worktree,
            // Docker creates mount points in the worktree. Keep them out of branch stashes and agent diffs.
            command = PrepareRuntimeFiles,
            env = new Dictionary<string, string>
            {
                ["AIHUB_CACHE_EXCLUDES"] = string.Join('\n', plan.WorktreeCacheDirectories
                    .Select(path => "/" + Regex.Replace(path, @"[\\*?\[\]]", @"\$&") + "/")),
            },
            timeout_s = 30,
        }, ct: ct, managedProjectId: target.ProjectId);
        var configRoot = runtimeDirectory is null ? worktree : row.Id;
        var file = runtimeDirectory is null ? ComposeGenerator.FilePath : runtimeDirectory + "/docker-compose.yml";
        if (runtimeDirectory is not null)
        {
            await station.RunAsync(row.TenantId, target.Id, "exec.run",
                new { worktree_id = configRoot,
                    command = $"test ! -L .aihub && test ! -L .aihub/task-previews && test ! -L {runtimeDirectory} && mkdir -p {runtimeDirectory}" }, ct: ct, managedProjectId: target.ProjectId);
            await station.RunAsync(row.TenantId, target.Id, "fs.write",
                new { worktree_id = configRoot, path = ".aihub/.gitignore", content = "*\n" }, ct: ct, managedProjectId: target.ProjectId);
        }
        await station.RunAsync(row.TenantId, target.Id, "fs.write",
            new { worktree_id = configRoot, path = file, content = plan.Yaml }, ct: ct, managedProjectId: target.ProjectId);
        await WritePreviewProxyAsync(row, target, configRoot, plan, runtimeDirectory, ct);
        await WriteEnvFileAsync(row, target, configRoot, runtimeDirectory is null ? ComposeGenerator.EnvFilePath : runtimeDirectory + "/app.env", null, ct);
        var seconds = options.Value.RuntimeUpTimeoutSeconds;
        await station.RunAsync(row.TenantId, target.Id, "docker.compose.up",
            new { project = compose, worktree_id = configRoot, file, recreate = target.ProjectId is not null, timeout_s = seconds },
            TimeSpan.FromSeconds(seconds), ct: ct, managedProjectId: target.ProjectId);
        return new RuntimeDetail { Message = null, ErrorCode = null, MemEstimateMb = plan.EstimateMb, StartedAt = clock.GetUtcNow() };
    }

    /// <summary>
    /// Writes the development variables to <c>.aihub/.env</c> with mode 0600. The content travels as a job secret mapped to an environment
    /// variable of the shell (never argv, never the job input); <c>.aihub/.gitignore</c> (<c>*</c>) keeps the file out of version control.
    /// </summary>
    internal async Task WriteEnvFileAsync(ProjectRow row, RuntimeStation target, string worktree, string path, IReadOnlyDictionary<string, string>? extra, CancellationToken ct)
    {
        var values = await env.DevelopmentValuesAsync(row.TenantId, row.Id, ct);
        var file = EnvFormat.File(values);
        if (path == ComposeGenerator.EnvFilePath)
            file += $"AIHUB_PORT={row.Port}\nAIHUB_ARTIFACT_DIR=../{row.Id}-artifacts\n";
        if (extra is not null)
            file += EnvFormat.File(extra);
        await station.RunAsync(row.TenantId, target.Id, "exec.run", new
        {
            worktree_id = worktree,
            command = $"test ! -L {path} && umask 077 && printf '%s' \"$AIHUB_ENV_FILE\" > {path} && chmod 600 {path}",
            secret_env = new Dictionary<string, string> { ["AIHUB_ENV_FILE"] = EnvFileSecret },
            timeout_s = 30,
        }, secrets: new Dictionary<string, string> { [EnvFileSecret] = file }, ct: ct, managedProjectId: target.ProjectId);
    }

    private const string EnvFileSecret = "env_file";

    /// <summary>Writes the console-reporter sidecar's nginx config and script under <c>.aihub/</c> (git-ignored, dev only).</summary>
    private async Task WritePreviewProxyAsync(ProjectRow row, RuntimeStation target, string worktree, ComposePlan plan, string? runtimeDirectory, CancellationToken ct)
    {
        if (plan.Preview is not { Port: { } port } preview)
        {
            return;
        }

        var directory = runtimeDirectory is null ? PreviewProxy.Directory : runtimeDirectory + "/preview-proxy";
        await station.RunAsync(row.TenantId, target.Id, "exec.run",
            new { worktree_id = worktree, command = $"test ! -L {directory} && mkdir -p {directory}", timeout_s = 30 }, ct: ct, managedProjectId: target.ProjectId);
        await station.RunAsync(row.TenantId, target.Id, "fs.write",
            new { worktree_id = worktree, path = directory + "/default.conf", content = PreviewProxy.Config(preview.Name, port) }, ct: ct, managedProjectId: target.ProjectId);
        await station.RunAsync(row.TenantId, target.Id, "fs.write",
            new { worktree_id = worktree, path = directory + "/preview.js", content = PreviewProxy.Script }, ct: ct, managedProjectId: target.ProjectId);
    }

    internal async Task StopAsync(ProjectRow row, RuntimeStation target, string compose, RuntimeDetail detail, bool remove, CancellationToken ct)
    {
        if (target.ProjectId is not null || detail.Repository is not null)
        {
            var repository = detail.Repository;
            await station.RunAsync(row.TenantId, target.Id, remove ? "docker.compose.down" : "docker.compose.action", new
            {
                project = compose, worktree_id = row.Id, file = repository?.File ?? ComposeGenerator.FilePath,
                profiles = repository?.Profiles ?? [], env_file = repository is null ? null : ComposeGenerator.EnvFilePath,
                action = "stop", optional_file = true, timeout_s = 180,
            }, TimeSpan.FromSeconds(210), ct: ct, managedProjectId: target.ProjectId);
            return;
        }

        var hasShared = await db.TaskPreviews.AnyAsync(x => x.ProjectId == row.Id &&
            x.DatabaseMode == TaskPreviewDatabases.Shared && x.State != RuntimeStates.Sleeping, ct);
        if (remove && !hasShared)
        {
            await station.RunAsync(row.TenantId, row.RunnerId, "docker.compose.down",
                new { project = compose, worktree_id = row.Id, file = ComposeGenerator.FilePath, timeout_s = 180 }, TimeSpan.FromSeconds(210), ct: ct);
            return;
        }

        string[]? services = null;
        if (hasShared)
        {
            var detection = await db.Detections.AsNoTracking().SingleAsync(x => x.ProjectId == row.Id, ct);
            services = ComposeGenerator.Build(ProjectView.ServicesOf(detection), row.Port).Services.Where(x => x.IsApp)
                .Select(x => x.Name).Append(PreviewProxy.Service).ToArray();
        }
        await station.RunAsync(row.TenantId, row.RunnerId, "docker.compose.action",
            new { project = compose, worktree_id = row.Id, file = ComposeGenerator.FilePath, action = "stop", services = services ?? [],
                optional_file = true, timeout_s = 120 }, TimeSpan.FromSeconds(150), ct: ct);
    }

    /// <summary>Reads the containers of a starting or running project and moves it to running, crashed or stopped.</summary>
    public async Task MonitorAsync(ProjectRow row, bool withStats, CancellationToken ct)
    {
        var compose = ProjectRuntimeNames.ComposeProject(row.Id);
        var detection = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == row.Id, ct);
        if (detection is null)
        {
            return;
        }

        var plan = ComposeGenerator.Build(ProjectView.ServicesOf(detection), row.Port);
        var detail = RuntimeDetail.Parse(row.RuntimeDetailJson);
        RuntimeStation target;
        try
        {
            target = await placement.ResolveAsync(row, ct);
        }
        catch (ProblemException) when (row.VpsId is not null)
        {
            var unavailable = (detail with { Message = "The project's VPS station is unavailable.", ErrorCode = "vps_unavailable" }).ToJson();
            await db.Projects.Where(x => x.Id == row.Id && x.RuntimeWork == null && x.RuntimeState == row.RuntimeState)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.RuntimeDetailJson, unavailable), ct);
            return;
        }
        var (state, next) = await InspectAsync(row, row.Id, compose, plan, row.RuntimeState, detail, withStats,
            detail.Repository?.File ?? ComposeGenerator.FilePath, ct, target);
        var statuses = next.Services;
        var now = clock.GetUtcNow();
        var json = next.ToJson();
        var expected = row.RuntimeState;
        await db.Projects.Where(x => x.Id == row.Id && x.RuntimeWork == null && x.RuntimeState == expected).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.RuntimeState, state)
            .SetProperty(x => x.RuntimeDetailJson, json), ct);
        if (state == RuntimeStates.Crashed && expected != RuntimeStates.Crashed && statuses.FirstOrDefault(x => x.State == ServiceStates.Crashed) is { } failed)
        {
            await problems.ReportCrashAsync(row, failed.Name, failed.ExitCode, failed.LastLines, ct);
        }

        if (state == RuntimeStates.Running && TryDuration(row.SleepAfter) is { } after)
        {
            var due = now + after;
            await db.Projects.Where(x => x.Id == row.Id && x.SleepDueAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.SleepDueAt, due), ct);
        }
    }

    internal async Task<(string State, RuntimeDetail Detail)> InspectAsync(ProjectRow row, string worktree, string compose,
        ComposePlan plan, string runtimeState, RuntimeDetail detail, bool withStats, string file, CancellationToken ct, RuntimeStation? target = null)
    {
        target ??= new RuntimeStation(row.RunnerId, null);
        var (_, ps) = await station.RunAsync(row.TenantId, target.Id, "docker.ps",
            new { all = true, compose_project = compose, worktree_id = worktree }, ct: ct, managedProjectId: target.ProjectId);
        var containers = ContainerInfo.ParseAll(ps);
        var starting = runtimeState == RuntimeStates.Starting;
        var previous = detail.Services.ToDictionary(x => x.Name);
        var statuses = new List<ServiceStatus>();
        var monitored = detail.Repository is null ? plan.Services : containers.Select(x => x.Service)
            .Concat(previous.Keys).Where(name => name.Length > 0).Distinct(StringComparer.Ordinal)
            .Select(name => new PlannedService(name, name, true, false, null, 0)).ToList();
        foreach (var service in monitored)
        {
            var instances = containers.Where(x => x.Service == service.Name).ToArray();
            var status = RuntimeClassifier.Classify(service, instances.FirstOrDefault(), starting);
            if (detail.Repository is not null && instances.Length > 1)
            {
                status = instances.Select(x => RuntimeClassifier.Classify(service, x, starting))
                    .OrderBy(x => x.State switch { ServiceStates.Crashed => 0, ServiceStates.Starting => 1, ServiceStates.Stopped => 2, _ => 3 }).First();
            }
            if (status.State == ServiceStates.Crashed)
            {
                var lines = previous.TryGetValue(status.Name, out var old) && old.State == ServiceStates.Crashed && old.LastLines is not null
                    ? old.LastLines
                    : await LastLinesAsync(row, target, worktree, compose, service.Name, file, detail.Repository, ct);
                status = status with { LastLines = lines };
            }

            statuses.Add(status);
        }

        var state = detail.Repository is null ? RuntimeClassifier.ProjectState(runtimeState, statuses, plan.Preview)
            : RuntimeClassifier.RepositoryState(runtimeState, statuses);
        var message = detail.Message;
        if (state == RuntimeStates.Starting && detail.StartedAt is { } started && (clock.GetUtcNow() - started).TotalSeconds > options.Value.StartTimeoutSeconds)
        {
            state = RuntimeStates.Crashed;
            message = "The project did not become ready in time. Check the logs.";
        }

        if (state == RuntimeStates.Crashed && statuses.FirstOrDefault(x => x.State == ServiceStates.Crashed) is { } crashed)
        {
            message = $"{crashed.Name} stopped unexpectedly" + (crashed.ExitCode is { } exit ? $" (exit {exit})." : ".");
        }
        else if (state != RuntimeStates.Crashed)
        {
            message = state == RuntimeStates.Starting ? "Installing dependencies and starting the dev servers" : null;
        }

        var memory = detail.MemUsedBytes;
        if (withStats && state is RuntimeStates.Running or RuntimeStates.Starting)
        {
            memory = await MemoryAsync(row, target, worktree, compose, ct) ?? memory;
        }

        var next = detail with { Services = statuses, Message = message, MemUsedBytes = memory, MemEstimateMb = detail.Repository is null ? plan.EstimateMb : null, ErrorCode = detail.ErrorCode == "vps_unavailable" ? null : detail.ErrorCode };
        return (state, next);
    }

    /// <summary>Queues a sleep for running projects whose idle time is over.</summary>
    public async Task<int> SleepIdleAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return await db.Projects.Where(x => x.ArchivedAt == null && x.RuntimeState == RuntimeStates.Running && x.RuntimeWork == null
                                            && x.SleepDueAt != null && x.SleepDueAt <= now &&
                                            (x.VpsId == null || !db.TaskPreviews.Any(p => p.ProjectId == x.Id &&
                                                p.DatabaseMode == TaskPreviewDatabases.Shared &&
                                                (p.State == RuntimeStates.Starting || p.State == RuntimeStates.Running))))
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.RuntimeWork, RuntimeWorks.Sleep), ct);
    }

    private async Task<long?> MemoryAsync(ProjectRow row, RuntimeStation target, string worktree, string compose, CancellationToken ct)
    {
        try
        {
            var (_, output) = await station.RunAsync(row.TenantId, target.Id, "docker.stats",
                new { compose_project = compose, worktree_id = worktree }, ct: ct, managedProjectId: target.ProjectId);
            return output.TryGetProperty("mem_bytes", out var bytes) && bytes.ValueKind == JsonValueKind.Number && bytes.TryGetInt64(out var value) ? value : null;
        }
        catch (StationException)
        {
            return null;
        }
    }

    private async Task<IReadOnlyList<string>?> LastLinesAsync(ProjectRow row, RuntimeStation target, string worktree, string compose, string service, string file, RepositoryRuntime? repository, CancellationToken ct)
    {
        try
        {
            var (job, _) = await station.RunAsync(row.TenantId, target.Id, "docker.compose.logs", new
            {
                project = compose, worktree_id = worktree, file, services = new[] { service },
                profiles = repository?.Profiles ?? [], env_file = repository is null ? null : ComposeGenerator.EnvFilePath,
                tail = LastLineCount, timeout_s = 20,
            }, TimeSpan.FromSeconds(30), ct: ct, managedProjectId: target.ProjectId);
            var events = await station.EventsAsync(row.TenantId, job.Id, ct);
            return events.Select(x => LogLines.Parse(x.Payload, compose)).OfType<LogLines.Line>().Select(x => x.Text).TakeLast(LastLineCount).ToList();
        }
        catch (StationException)
        {
            return null;
        }
    }

    internal static TimeSpan? TryDuration(string? value)
    {
        try
        {
            return string.IsNullOrEmpty(value) ? null : XmlConvert.ToTimeSpan(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
