using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tests.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Tests;

internal sealed partial class TestsWorker(IServiceScopeFactory scopes, ILogger<TestsWorker> logger, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                if (await scope.ServiceProvider.GetRequiredService<RunExecution>().TakeOneAsync(stoppingToken)) continue;
            }
            catch (Exception error) when (!stoppingToken.IsCancellationRequested)
            {
                WorkerError(logger, error);
            }
            await Task.Delay(TimeSpan.FromSeconds(1), clock, stoppingToken);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Browser tests worker failed")]
    private static partial void WorkerError(ILogger logger, Exception error);
}

internal sealed class RunExecution(TestsDbContext db, IProjectPreview previews, IBrowserPreviewTarget target, BrowserJobs browser,
    BrowserEvidence evidence, IRunnerJobDispatcher jobs, TestsNotifications notifications, TimeProvider clock)
{
    public async Task<bool> TakeOneAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var until = now.Add(BrowserJobs.Timeout + TimeSpan.FromSeconds(30));
        var rows = await db.Runs.FromSqlInterpolated($"""
            UPDATE ui_tests.runs SET status = 'running', lease_until = {until}
            WHERE id = (SELECT id FROM ui_tests.runs
                        WHERE status = 'queued' OR (status = 'running' AND lease_until < {now})
                        ORDER BY (task_id IS NULL), id LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).ToListAsync(ct);
        if (rows.Count == 0) return false;
        var run = rows[0];
        await notifications.PublishAsync(run.TenantId, run.ProjectId, run.Id, run.TaskId is null ? null : run.OwnerId, ct);

        BrowserResult result;
        try
        {
            result = await ExecuteAsync(run, ct);
        }
        catch (ProblemException error)
        {
            result = BrowserResult.Failure(error.Detail ?? error.Title);
        }
        catch (JsonException)
        {
            result = BrowserResult.Failure("The browser runner returned an invalid result.");
        }

        if (run.ResultJson is { } earlier)
            result = result with { PreviousAttempt = JsonSerializer.Deserialize<BrowserResult>(earlier, RunView.Json) };
        run.Status = RunStates.Aggregate(result.Status, run.Attempt);
        run.ResultJson = JsonSerializer.Serialize(result, RunView.Json);
        run.LeaseUntil = null;
        run.JobId = null;
        await db.SaveChangesAsync(ct);
        await notifications.PublishAsync(run.TenantId, run.ProjectId, run.Id, run.TaskId is null ? null : run.OwnerId, ct);

        if (run.Status == RunStates.Failed)
            await notifications.FailureAsync(run, result.Error, ct);

        await db.Uploads.Where(grant => grant.ExpiresAt < now).ExecuteDeleteAsync(ct);
        await db.Artifacts.Where(artifact => artifact.RunId.StartsWith("uie_") && artifact.CreatedAt < now.AddHours(-1)).ExecuteDeleteAsync(ct);
        return true;
    }

    private async Task<BrowserResult> ExecuteAsync(RunRow run, CancellationToken ct)
    {
        while (true)
        {
            if (run.JobId is null)
            {
                if (run.TaskId is null && (await previews.GetAsync(run.TenantId, run.ProjectId, ct)).Ref != run.PreviewRef)
                    return BrowserResult.Failure("The preview branch changed before the run started.");
                var origin = run.TaskId is { } task
                    ? await target.ResolveTaskAsync(run.TenantId, run.ProjectId, task, ct)
                    : await target.ResolveAsync(run.TenantId, run.ProjectId, ct);
                var runner = await browser.ResolveAsync(run.TenantId, BrowserJobs.Run, ct);
                var (key, token) = await evidence.GrantAsync(run.Id, run.Video, false, ct);
                var job = await browser.DispatchAsync(runner, BrowserJobs.Run, new
                {
                    origin, source = run.Source, video = run.Video, run_id = run.Id, upload_key = key,
                }, token, null, ct);
                run.JobId = job.Id;
                run.RunnerTenant = runner.TenantId;
                run.Attempt++;
                run.LeaseUntil = clock.GetUtcNow().Add(BrowserJobs.Timeout + TimeSpan.FromSeconds(30));
                await db.SaveChangesAsync(ct);
                await notifications.PublishAsync(run.TenantId, run.ProjectId, run.Id, run.TaskId is null ? null : run.OwnerId, ct);
            }
            var completed = await jobs.WaitAsync(run.RunnerTenant!, run.JobId, BrowserJobs.Timeout, ct);
            if (!completed.IsFinished)
            {
                await jobs.CancelAsync(run.RunnerTenant!, run.JobId, "Browser test timed out", ct);
                return BrowserResult.Failure("Browser test timed out.");
            }
            if (completed.Status != RunnerJobStatus.Succeeded || completed.Output is not { } output)
                return BrowserResult.Failure(completed.Error?.Message ?? "The browser job stopped.");
            var result = output.Deserialize<BrowserResult>(RunView.Json) ?? throw new JsonException();
            if (run.TaskId is null && (await previews.GetAsync(run.TenantId, run.ProjectId, ct)).Ref != run.PreviewRef)
                return BrowserResult.Failure("The preview branch changed during the run.");
            if (run.Attempt >= 2 || result.Status != RunStates.Failed || !result.Steps.Any(step => step.Status == RunStates.Failed))
                return result;
            run.ResultJson = JsonSerializer.Serialize(result, RunView.Json);
            run.JobId = null;
            await db.SaveChangesAsync(ct);
        }
    }
}
