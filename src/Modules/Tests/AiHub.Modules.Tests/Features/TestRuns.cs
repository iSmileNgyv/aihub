using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tests.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tests;

internal sealed record RunPage(RunView[] Items, string? NextCursor = null);

internal sealed class TestRuns(TestsDbContext db, ScenarioFiles files, IProjectPreview previews, ITaskPreviewLifecycle taskPreviews, IBrowserPreviewTarget target,
    BrowserJobs browser, IRunnerJobDispatcher jobs, IPrefixedIdGenerator ids, TimeProvider clock, TestsNotifications notifications)
{
    private const int PageSize = 20;

    public async Task<RunPage> StartAsync(string tenant, string project, string owner, string? scenario, bool video, CancellationToken ct)
    {
        if (scenario is not null && !ScenarioFiles.IsScenarioPath(scenario))
            throw Problems.NotFound("Scenario not found");
        var preview = await previews.GetAsync(tenant, project, ct);
        await target.ResolveAsync(tenant, project, ct);
        await browser.ResolveAsync(tenant, BrowserJobs.Run, ct);
        var rows = await EnqueueAsync(tenant, project, owner, scenario, video, preview.Ref, null, null, ct);
        return new(rows.Select(row => RunView.From(row)).ToArray());
    }

    internal async Task<RunRow[]> EnqueueAsync(string tenant, string project, string owner, string? scenario, bool video,
        string? branch, string? task, string? commit, CancellationToken ct)
    {
        var workspace = task is null ? null : await taskPreviews.WorkspaceAsync(tenant, project, task, ct)
            ?? throw Problems.Conflict("task_preview_unavailable", "The task worktree is no longer available.");
        var scenarios = await files.ListAsync(tenant, project, scenario, ct, workspace);
        if (task is null && (await previews.GetAsync(tenant, project, ct)).Ref != branch)
            throw Problems.Conflict("preview_changed", "The preview branch changed while reading the scenarios.");
        var now = clock.GetUtcNow();
        var rows = scenarios.Select(file => new RunRow { Id = ids.Create("uit"), TenantId = tenant, ProjectId = project, OwnerId = owner,
            TaskId = task, Commit = commit, Scenario = file.Path, Name = file.Name, PreviewRef = branch, Video = video,
            Source = file.Source ?? "", CreatedAt = now, Status = file.Error is null ? RunStates.Queued : RunStates.Failed,
            ResultJson = file.Error is null ? null : JsonSerializer.Serialize(BrowserResult.Failure(file.Error), RunView.Json) }).ToArray();
        db.Runs.AddRange(rows);
        await db.SaveChangesAsync(ct);
        foreach (var failed in rows.Where(row => row.Status == RunStates.Failed))
            await notifications.FailureAsync(failed, RunView.From(failed).Error, ct);
        return rows;
    }

    internal async Task RecordFailureAsync(string tenant, string project, string owner, string task, string? commit, string error, CancellationToken ct)
    {
        var row = new RunRow { Id = ids.Create("uit"), TenantId = tenant, ProjectId = project, OwnerId = owner, TaskId = task,
            Commit = commit, Scenario = ScenarioFiles.Directory, Name = "Browser scenarios", Source = "", CreatedAt = clock.GetUtcNow(),
            Status = RunStates.Failed, ResultJson = JsonSerializer.Serialize(BrowserResult.Failure(error), RunView.Json) };
        db.Runs.Add(row);
        await db.SaveChangesAsync(ct);
        await notifications.FailureAsync(row, error, ct);
    }

    public async Task<RunPage> ListAsync(Subject caller, string project, string? scenario, string? before, CancellationToken ct)
    {
        var query = VisibleRuns(caller, project);
        if (scenario is not null) query = query.Where(row => row.Scenario == scenario);
        if (before is not null) query = query.Where(row => string.Compare(row.Id, before) < 0);
        var rows = await query.OrderByDescending(row => row.Id).Take(PageSize + 1).ToArrayAsync(ct);
        return new(rows.Take(PageSize).Select(row => RunView.From(row)).ToArray(), rows.Length > PageSize ? rows[PageSize - 1].Id : null);
    }

    public Task<int> CountLatestFailuresAsync(Subject caller, string project, CancellationToken ct)
    {
        var finished = VisibleRuns(caller, project).Where(row => row.Status == RunStates.Passed || row.Status == RunStates.Failed || row.Status == RunStates.Flaky);
        return finished.CountAsync(row => row.Status == RunStates.Failed && !finished.Any(newer =>
            newer.Scenario == row.Scenario && string.Compare(newer.Id, row.Id) > 0), ct);
    }

    public async Task<RunRow> GetAsync(Subject caller, string project, string id, CancellationToken ct) =>
        await VisibleRuns(caller, project).SingleOrDefaultAsync(row => row.Id == id, ct)
        ?? throw Problems.NotFound("Browser test run not found");

    private IQueryable<RunRow> VisibleRuns(Subject caller, string project) =>
        db.Runs.AsNoTracking().Where(row => row.TenantId == caller.TenantId && row.ProjectId == project &&
            (row.TaskId == null || row.OwnerId == caller.Id));

    public async Task<RunView> DetailAsync(RunRow row, CancellationToken ct)
    {
        if (row.Status != RunStates.Running || row.JobId is null || row.RunnerTenant is null) return RunView.From(row);
        var job = await jobs.GetAsync(row.RunnerTenant, row.JobId, ct);
        if (job is null) return RunView.From(row);
        var events = await jobs.GetEventsAsync(row.RunnerTenant, row.JobId, 0, ct);
        var steps = events.Where(entry => entry.Attempt == job.Attempt && entry.Type == "job.event" && entry.Payload.TryGetProperty("step", out _))
            .Select(entry => entry.Payload.GetProperty("step").Deserialize<StepResult>(RunView.Json)!)
            .OrderBy(step => step.Index).ToArray();
        return RunView.From(row, steps);
    }
}
