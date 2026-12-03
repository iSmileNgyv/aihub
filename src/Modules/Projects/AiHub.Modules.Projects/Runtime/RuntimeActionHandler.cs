using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Runners.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Runtime;

internal static class RuntimeActions
{
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Restart = "restart";
    public const string Wake = "wake";
    public const string Sleep = "sleep";
    public const string ShowBase = "show_base";
    public const string FollowTask = "follow_task";
}

/// <summary>
/// Validates a runtime action and queues it for <see cref="RuntimeWorker"/>. The checks that can fail the user's request
/// (stack without a dev runtime, not enough memory, offline server) run here, before anything is queued.
/// </summary>
internal sealed class RuntimeActionHandler(
    ProjectsDbContext db, ProjectScope scope, IRunnerDirectory runners, IOptions<ProjectOptions> options, TimeProvider clock, IPreviewUrlProvider previews, IPreviewBranchSwitch branchSwitch, RuntimePlacement placement, StationClient station)
{
    private static readonly TimeSpan TouchEvery = TimeSpan.FromSeconds(30);

    public async Task<ProjectRuntimeView> GetAsync(string id, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var row = await scope.GetAsync(caller, id, ct);
        await TouchAsync(row, ct);
        return await RuntimeViewAsync(caller, row, ct);
    }

    public async Task<ProjectRuntimeView> ApplyAsync(string id, JsonElement body, CancellationToken ct)
    {
        var action = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("action", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;
        var caller = await scope.CallerAsync(ct);
        if (action is RuntimeActions.ShowBase or RuntimeActions.FollowTask)
        {
            await scope.GetAsync(caller, id, ct);
            await branchSwitch.SwitchAsync(caller, id, action == RuntimeActions.FollowTask, ct);
            db.ChangeTracker.Clear();
            return await RuntimeViewAsync(caller, await scope.GetAsync(caller, id, ct), ct);
        }

        var work = action switch
        {
            RuntimeActions.Start or RuntimeActions.Wake => RuntimeWorks.Start,
            RuntimeActions.Restart => RuntimeWorks.Restart,
            RuntimeActions.Sleep => RuntimeWorks.Sleep,
            RuntimeActions.Stop => RuntimeWorks.Stop,
            _ => throw Problems.Validation(new Dictionary<string, string[]> { ["action"] = ["Use start, stop, restart, wake or sleep."] }),
        };

        await using var transaction = await TaskPreviews.LockAsync(db, id, ct);
        var row = await scope.GetAsync(caller, id, ct);
        if (row.Status != ProjectStatuses.Ready)
        {
            throw Problems.Conflict("project_not_ready", "The project is not ready yet", "Wait until the code is on the server and scanned.");
        }

        if (row.RuntimeWork is not null)
        {
            throw Problems.Conflict("runtime_busy", "The project is busy", $"It is still processing '{row.RuntimeWork}'.");
        }

        if (row.VpsId is not null && work is RuntimeWorks.Stop or RuntimeWorks.Sleep or RuntimeWorks.Restart &&
            await db.TaskPreviews.AnyAsync(p => p.ProjectId == row.Id && p.DatabaseMode == TaskPreviewDatabases.Shared &&
                (p.State == RuntimeStates.Starting || p.State == RuntimeStates.Running), ct))
            throw Problems.Conflict("shared_task_previews_active", "Close the previews using the base database first");

        var next = row.RuntimeState;
        if (work is RuntimeWorks.Start or RuntimeWorks.Restart)
        {
            if (work == RuntimeWorks.Start && row.RuntimeState is RuntimeStates.Running or RuntimeStates.Starting)
            {
                return await RuntimeViewAsync(caller, row, ct);
            }

            await PreflightAsync(caller.TenantId, row, ct);
            next = RuntimeStates.Starting;
        }
        else if ((work == RuntimeWorks.Sleep && row.RuntimeState is RuntimeStates.Sleeping or RuntimeStates.Stopped)
                 || (work == RuntimeWorks.Stop && row.RuntimeState == RuntimeStates.Stopped))
        {
            return await RuntimeViewAsync(caller, row, ct);
        }

        var now = clock.GetUtcNow();
        var starting = next == RuntimeStates.Starting;
        var detail = RuntimeDetail.Parse(row.RuntimeDetailJson) with { Message = starting ? "Queued" : "Working", ErrorCode = null };
        var json = detail.ToJson();
        var changed = await db.Projects.Where(x => x.Id == id && x.RuntimeWork == null).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.RuntimeWork, work)
            .SetProperty(x => x.RuntimeLeaseUntil, (DateTimeOffset?)null)
            .SetProperty(x => x.RuntimeState, next)
            .SetProperty(x => x.RuntimeDetailJson, json)
            .SetProperty(x => x.LastActiveAt, now)
            .SetProperty(x => x.SleepDueAt, (DateTimeOffset?)null), ct);
        if (changed == 0)
        {
            throw Problems.Conflict("runtime_busy", "The project is busy");
        }

        await transaction.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return await RuntimeViewAsync(caller, await scope.GetAsync(caller, id, ct), ct);
    }

    private async Task<ProjectRuntimeView> RuntimeViewAsync(Subject caller, ProjectRow row, CancellationToken ct) =>
        ProjectView.RuntimeOf(row, previews, await scope.CanSeePreviewTaskAsync(caller, row, ct));

    /// <summary>Refuses a start that cannot work: a stack without a dev runtime, an offline server, or not enough free memory.</summary>
    private async Task PreflightAsync(string tenantId, ProjectRow row, CancellationToken ct)
    {
        var runner = (await runners.ListAsync(tenantId, ct)).FirstOrDefault(x => x.Id == row.RunnerId);
        if (runner is not { Online: true })
            throw Problems.Conflict("runner_offline", "The project's worktree station is offline");

        var target = await placement.ResolveAsync(row, ct);
        if (await RuntimePlacement.AllowsNativeAsync(row, runners, ct))
        {
            try
            {
                if (await RepositoryRuntime.ReadAsync(row, station, ct) is not null)
                    return;
            }
            catch (StationException error)
            {
                throw new ProblemException(StatusCodes.Status422UnprocessableEntity, error.Code, "This project cannot run yet", error.Message);
            }
        }
        var detection = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == row.Id, ct);
        var services = detection is null ? [] : ProjectView.ServicesOf(detection);
        var plan = ComposeGenerator.Build(services, row.Port);
        if (plan.Problems.Count > 0)
        {
            var problem = plan.Problems[0];
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, problem.Code, "This project cannot run yet", problem.Message);
        }

        var own = RuntimeDetail.Parse(row.RuntimeDetailJson).MemUsedBytes ?? 0;
        if (MemoryGuard.Shortfall(plan.EstimateMb, target.ProjectId is null ? runner.MemTotalBytes : target.MemTotalBytes,
                target.ProjectId is null ? runner.MemUsedBytes : target.MemUsedBytes, row.RuntimeState is RuntimeStates.Running or RuntimeStates.Starting ? own : 0,
                options.Value.MemoryReserveMb) is { } shortfall)
        {
            throw Problems.Conflict("insufficient_memory", "Not enough free memory on this server",
                $"The project needs about {shortfall.NeededMb} MB but only {shortfall.FreeMb} MB is free. Stop another project or choose a bigger server.");
        }
    }

    /// <summary>Viewing the project counts as activity: it keeps an open preview from going to sleep.</summary>
    private async Task TouchAsync(ProjectRow row, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (row.RuntimeState is RuntimeStates.Stopped or RuntimeStates.Sleeping || (row.LastActiveAt is { } last && now - last < TouchEvery))
        {
            return;
        }

        var due = row.RuntimeState == RuntimeStates.Running && RuntimeRunner.TryDuration(row.SleepAfter) is { } after ? now + after : (DateTimeOffset?)null;
        await db.Projects.Where(x => x.Id == row.Id && x.RuntimeWork == null).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.LastActiveAt, now)
            .SetProperty(x => x.SleepDueAt, x => due ?? x.SleepDueAt), ct);
        row.LastActiveAt = now;
    }
}
