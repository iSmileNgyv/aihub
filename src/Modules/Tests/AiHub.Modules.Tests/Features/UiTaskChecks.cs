using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Tests.Contracts;
using AiHub.Modules.Tests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Tests;

internal sealed class UiTaskChecks(TestsDbContext db, TestRuns runs, IOptions<UiTestsOptions> options, TimeProvider clock) : IUiTaskChecks
{
    public async Task RunBeforeReviewAsync(string tenantId, string projectId, string taskId, string ownerId, string branch, string? commit, CancellationToken ct)
    {
        if (!options.Value.BeforeReview) return;
        var batch = await Query(tenantId, projectId, taskId).Where(row => row.Commit == commit).Select(row => row.Id).ToArrayAsync(ct);
        if (batch.Length == 0)
        {
            try
            {
                batch = (await runs.EnqueueAsync(tenantId, projectId, ownerId, null, false, branch, taskId, commit, ct))
                    .Select(row => row.Id).ToArray();
            }
            catch (ProblemException error)
            {
                await runs.RecordFailureAsync(tenantId, projectId, ownerId, taskId, commit, error.Detail ?? error.Title, ct);
                return;
            }
        }

        var until = clock.GetUtcNow().AddMinutes(5);
        while (batch.Length > 0 && clock.GetUtcNow() < until
            && await db.Runs.AnyAsync(row => batch.Contains(row.Id) && (row.Status == RunStates.Queued || row.Status == RunStates.Running), ct))
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
    }

    public async Task<IReadOnlyList<UiTaskCheck>> ReadAsync(string tenantId, string projectId, string taskId, CancellationToken ct)
    {
        var rows = await Query(tenantId, projectId, taskId).OrderByDescending(row => row.Id).ToArrayAsync(ct);
        if (rows.Length == 0) return [];
        return rows.Where(row => row.Commit == rows[0].Commit)
            .DistinctBy(row => row.Scenario).OrderBy(row => row.Scenario).Select(row => Map(RunView.From(row))).ToArray();
    }

    internal static UiTaskCheck Map(RunView run) => new($"UI · {run.Name}", run.Status switch
    {
        RunStates.Passed or RunStates.Flaky => "passed",
        RunStates.Failed => "failed",
        RunStates.Running => "running",
        _ => "pending",
    }, run.Status == RunStates.Flaky ? "Passed on retry (flaky)" : run.Error ?? run.Status, run.Id);

    private IQueryable<RunRow> Query(string tenant, string project, string task) =>
        db.Runs.AsNoTracking().Where(row => row.TenantId == tenant && row.ProjectId == project && row.TaskId == task);
}
