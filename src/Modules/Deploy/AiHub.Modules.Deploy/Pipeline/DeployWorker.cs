using AiHub.Modules.Deploy.Contracts;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Plugins.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Deploy.Pipeline;

/// <summary>
/// Picks queued deployments from the database (so work survives restarts and several hosts can share it) and runs them, one at a time per
/// environment. A deployment whose lease ran out while it was building was interrupted and is marked failed.
/// </summary>
internal sealed partial class DeployWorker(IServiceScopeFactory scopes, IOptions<DeployOptions> options, TimeProvider clock, ILogger<DeployWorker> logger) : BackgroundService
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
                WorkerFailed(logger, exception);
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
        var db = scope.ServiceProvider.GetRequiredService<DeployDbContext>();
        var now = clock.GetUtcNow();
        await db.Deployments.Where(x => (x.Status == DeploymentStatuses.Building || x.Status == DeploymentStatuses.Deploying) && x.LeaseUntil != null && x.LeaseUntil < now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, DeploymentStatuses.Failed).SetProperty(x => x.Error, "The deployment was interrupted (the host restarted).")
                .SetProperty(x => x.FinishedAt, now).SetProperty(x => x.LeaseUntil, (DateTimeOffset?)null), ct);
        var until = now.AddSeconds(options.Value.LeaseSeconds);
        // Serialize the short claim transactions so workers cannot claim two rows for the same environment.
        await using var claim = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('aihub.deploy.claim'))", ct);
        var claimed = (await db.Deployments.FromSqlInterpolated($"""
            UPDATE deploy.deployments SET status = 'building', lease_until = {until}, attempts = attempts + 1
            WHERE id = (SELECT d.id FROM deploy.deployments d
                        WHERE d.status = 'queued'
                          AND NOT EXISTS (SELECT 1 FROM deploy.deployments o WHERE o.environment_id = d.environment_id AND o.status IN ('building', 'deploying'))
                        ORDER BY d.created_at LIMIT 1 FOR UPDATE SKIP LOCKED)
            RETURNING *
            """).ToListAsync(ct)).SingleOrDefault();
        await claim.CommitAsync(ct);
        if (claimed is null)
        {
            return false;
        }

        try
        {
            await scope.ServiceProvider.GetRequiredService<PipelineRunner>().RunAsync(claimed, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WorkerFailed(logger, exception);
            claimed.Status = DeploymentStatuses.Failed;
            claimed.Error = "Unexpected error: " + exception.Message;
            claimed.FinishedAt = clock.GetUtcNow();
            claimed.LeaseUntil = null;
            await db.SaveChangesAsync(CancellationToken.None);
        }

        await NotifyPluginsAsync(scope.ServiceProvider, db, claimed, ct);
        return true;
    }

    /// <summary>Tells the plugins enabled for the project how the deployment ended (<c>deploy.after</c>). Never fails the worker.</summary>
    private async Task NotifyPluginsAsync(IServiceProvider services, DeployDbContext db, DeploymentRow deployment, CancellationToken ct)
    {
        if (services.GetService<IPluginHooks>() is not { } plugins)
        {
            return;
        }

        try
        {
            var kind = await db.Environments.AsNoTracking().Where(x => x.Id == deployment.EnvironmentId).Select(x => x.Kind).SingleOrDefaultAsync(ct);
            var data = System.Text.Json.JsonSerializer.SerializeToElement(new
            {
                deployment_id = deployment.Id, environment_id = deployment.EnvironmentId, environment_kind = kind, @ref = deployment.RefName, status = deployment.Status,
                error = deployment.Error, commit = deployment.Commit,
            });
            await plugins.DispatchAsync(new HookRequest(deployment.TenantId, deployment.ProjectId, HookEvents.DeployAfter, data, HookEvents.DeployAfter + ":" + deployment.Id,
                deployment.Trigger == "merge" ? null : deployment.TriggeredBy), ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            WorkerFailed(logger, exception);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Deploy worker failed")]
    private static partial void WorkerFailed(ILogger logger, Exception exception);
}
