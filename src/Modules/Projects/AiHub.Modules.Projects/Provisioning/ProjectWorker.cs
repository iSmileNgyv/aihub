using AiHub.Modules.Projects.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Provisioning;

/// <summary>
/// Picks up projects with pending work (clone, scan) from the database, so work survives restarts and several hosts can share it:
/// a row is claimed with <c>FOR UPDATE SKIP LOCKED</c> and a lease.
/// </summary>
internal sealed class ProjectWorker(IServiceScopeFactory scopes, IOptions<ProjectOptions> options, TimeProvider clock, ILogger<ProjectWorker> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var worked = false;
            try
            {
                worked = await RunOneAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ProjectLog.WorkerFailed(logger, exception);
            }

            if (!worked)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(options.Value.PollSeconds), clock, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    internal async Task<bool> RunOneAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ProjectsDbContext>();
        var now = clock.GetUtcNow();
        var until = now.AddSeconds(options.Value.LeaseSeconds);
        var claimed = (await db.Projects.FromSqlInterpolated($"""
            UPDATE projects.projects SET lease_until = {until}, attempts = attempts + 1
            WHERE id = (SELECT id FROM projects.projects
                        WHERE work IS NOT NULL AND archived_at IS NULL AND (lease_until IS NULL OR lease_until < {now})
                        ORDER BY created_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).ToListAsync(ct)).SingleOrDefault();
        if (claimed is null)
        {
            return false;
        }

        if (claimed.Attempts > options.Value.MaxAttempts)
        {
            claimed.Status = ProjectStatuses.Failed;
            claimed.StatusMessage = "Gave up after repeated attempts.";
            claimed.Work = null;
            claimed.LeaseUntil = null;
            await db.SaveChangesAsync(ct);
            return true;
        }

        await scope.ServiceProvider.GetRequiredService<ProjectJobRunner>().RunAsync(claimed, ct);
        return true;
    }
}
