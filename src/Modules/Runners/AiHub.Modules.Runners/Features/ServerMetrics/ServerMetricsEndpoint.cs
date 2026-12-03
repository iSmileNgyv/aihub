using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Runners.Features.ServerMetrics;

internal sealed class ServerMetricsEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(RunnerRoutes.ServerMetrics, async (string? scope, ServerMetricsHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(scope, ct)))
            .RequirePermission(RunnerPermissions.Metrics)
            .WithName("getServerMetrics").WithTags(RunnersModule.Tag);
}

internal sealed record RunnerCounts(int Online, int Offline);

internal sealed record ServerMetricsResponse(
    string Scope, int QueueDepth, int RunningTasks, RunnerCounts Runners, double? P95TaskStartSeconds, object? Platform);

internal sealed class ServerMetricsHandler(
    RunnersDbContext db, ICurrentTenant tenant, ICurrentUser user, RunnerConnections connections, TimeProvider clock)
{
    public async Task<ServerMetricsResponse> GetAsync(string? scope, CancellationToken ct)
    {
        var platform = string.Equals(scope, "platform", StringComparison.Ordinal);
        if (scope is not (null or "tenant" or "platform"))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["scope"] = ["Use tenant or platform."] });
        }

        if (platform && !user.IsPlatformAdmin)
        {
            throw Problems.Forbidden("Forbidden", "Platform metrics are for platform admins.");
        }

        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var jobs = platform ? db.Jobs.AsNoTracking() : db.Jobs.AsNoTracking().Where(x => x.TenantId == tenantId);
        var runners = platform ? db.Runners.AsNoTracking() : db.Runners.AsNoTracking().Where(x => x.TenantId == tenantId);
        var queued = await jobs.CountAsync(x => x.Status == JobStates.Queued, ct);
        var running = await jobs.CountAsync(x => x.Status == JobStates.Assigned || x.Status == JobStates.Running, ct);
        var ids = await runners.Where(x => x.RevokedAt == null).Select(x => x.Id).ToListAsync(ct);
        var online = ids.Count(connections.IsOnline);

        var since = clock.GetUtcNow().AddHours(-24);
        var waits = await jobs.Where(x => x.AcceptedAt != null && x.CreatedAt >= since)
            .Select(x => new { x.CreatedAt, x.AcceptedAt }).ToListAsync(ct);
        double? p95 = null;
        if (waits.Count > 0)
        {
            var sorted = waits.Select(x => (x.AcceptedAt!.Value - x.CreatedAt).TotalSeconds).Order().ToList();
            p95 = sorted[Math.Min(sorted.Count - 1, (int)Math.Ceiling(sorted.Count * 0.95) - 1)];
        }

        return new ServerMetricsResponse(platform ? "platform" : "tenant", queued, running,
            new RunnerCounts(online, ids.Count - online), p95, null);
    }
}
