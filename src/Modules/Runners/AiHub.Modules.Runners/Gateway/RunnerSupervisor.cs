using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Gateway;

/// <summary>
/// Housekeeping every few seconds: hub-side pings, dead connections (no frame for 45 s), queued jobs, expired leases
/// (the job moves to <c>attempt + 1</c> on a suitable runner) and metric retention.
/// </summary>
internal sealed class RunnerSupervisor(
    IServiceScopeFactory scopes, RunnerConnections connections, JobSecrets secrets,
    IOptions<RunnerOptions> options, TimeProvider clock, ILogger<RunnerSupervisor> logger) : BackgroundService
{
    private DateTimeOffset lastPrune = DateTimeOffset.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.SupervisorSeconds), clock);
        while (await WaitAsync(timer, stoppingToken))
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                RunnerLog.SupervisorFailed(logger, exception);
            }
        }
    }

    private static async Task<bool> WaitAsync(PeriodicTimer timer, CancellationToken ct)
    {
        try
        {
            return await timer.WaitForNextTickAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    internal async Task TickAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var settings = options.Value;
        foreach (var connection in connections.All.ToArray())
        {
            if (now - connection.LastReceived > TimeSpan.FromSeconds(settings.DeadSeconds))
            {
                RunnerLog.HeartbeatTimeout(logger, connection.RunnerId, settings.DeadSeconds);
                await connection.CloseAsync(1001, "heartbeat timeout");
            }
            else if (connection.PingDue(now, TimeSpan.FromSeconds(settings.PingSeconds)))
            {
                await connection.SendAsync(new { Type = "ping" }, ct);
            }
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
        var assigner = scope.ServiceProvider.GetRequiredService<JobAssigner>();

        var expired = await db.Jobs.Where(x => (x.Status == JobStates.Assigned || x.Status == JobStates.Running)
                                              && x.LeaseExpiresAt != null && x.LeaseExpiresAt < now).ToListAsync(ct);
        foreach (var job in expired)
        {
            if (job.Attempt >= settings.MaxAttempts || job.Pinned && !VpsTools.HostOperations.Contains(job.Tool))
            {
                job.Status = JobStates.Failed;
                job.FinishedAt = now;
                job.LeaseExpiresAt = null;
                job.ErrorJson = """{"code":"lease_expired","message":"The runner stopped reporting this job.","retryable":false}""";
                secrets.Remove(job.Id);
                continue;
            }

            job.Attempt++;
            job.Status = JobStates.Queued;
            job.LeaseExpiresAt = null;
            job.AcceptedAt = null;
        }

        var failedExpired = await db.Jobs.Where(x => x.Status == JobStates.Queued && x.Deadline < now).ToListAsync(ct);
        foreach (var job in failedExpired)
        {
            job.Status = JobStates.Failed;
            job.FinishedAt = now;
            job.ErrorJson = """{"code":"deadline_exceeded","message":"No runner picked the job up before its deadline.","retryable":false}""";
            secrets.Remove(job.Id);
        }

        await db.SaveChangesAsync(ct);

        var queued = await db.Jobs.Where(x => x.Status == JobStates.Queued && (x.NotBefore == null || x.NotBefore <= now))
            .OrderBy(x => x.CreatedAt).Take(100).ToListAsync(ct);
        foreach (var job in queued)
        {
            if (!job.Pinned && !connections.IsOnline(job.RunnerId))
            {
                await MoveToOnlineRunnerAsync(db, job, ct);
            }

            await assigner.TryAssignAsync(db, job, ct);
        }

        await scope.ServiceProvider.GetRequiredService<Features.Vps.VpsHandler>().ReconcileAsync(ct);

        if (now - lastPrune > TimeSpan.FromMinutes(10))
        {
            lastPrune = now;
            var cutoff = now - RunnerProtocol.MetricsRetention;
            await db.MetricPoints.Where(x => x.At < cutoff).ExecuteDeleteAsync(ct);
        }
    }

    /// <summary>A queued job whose runner is offline may run on another online runner of the tenant that offers the tool.</summary>
    private async Task MoveToOnlineRunnerAsync(RunnersDbContext db, JobRow job, CancellationToken ct)
    {
        var candidates = connections.All.Where(c => c.TenantId == job.TenantId && c.Capabilities.Contains(job.Tool)).ToArray();
        if (candidates.Length == 0)
        {
            return;
        }

        var chosen = candidates[0];
        var eligible = await db.Runners.AnyAsync(x => x.Id == chosen.RunnerId && x.RevokedAt == null &&
            x.Kind != RunnerProtocol.HostKind && x.Kind != RunnerProtocol.HandKind, ct);
        if (eligible)
        {
            job.RunnerId = chosen.RunnerId;
            await db.SaveChangesAsync(ct);
        }
    }
}
