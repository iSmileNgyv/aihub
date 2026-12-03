using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Runners.Features.RunnerMetrics;

internal sealed class RunnerMetricsEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(RunnerRoutes.Metrics, async (string runner_id, string? range, RunnerMetricsHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(runner_id, range, ct)))
            .RequirePermission(RunnerPermissions.Metrics)
            .WithName("getRunnersMetrics").WithTags(RunnersModule.Tag);
}

internal sealed record RunnerMetricsResponse(string RunnerId, MetricPointView? Current, IReadOnlyList<MetricPointView> Series);

internal sealed class RunnerMetricsHandler(RunnersDbContext db, RunnerAccess access, ICurrentTenant tenant, ICurrentUser user, TimeProvider clock)
{
    private static readonly Dictionary<string, TimeSpan> Ranges = new(StringComparer.Ordinal)
    {
        ["15m"] = TimeSpan.FromMinutes(15),
        ["1h"] = TimeSpan.FromHours(1),
        ["6h"] = TimeSpan.FromHours(6),
        ["24h"] = TimeSpan.FromHours(24),
    };

    public async Task<RunnerMetricsResponse> GetAsync(string runnerId, string? range, CancellationToken ct)
    {
        if (!Ranges.TryGetValue(range ?? "1h", out var window))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["range"] = ["Use 15m, 1h, 6h or 24h."] });
        }

        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var runner = await access.GetAsync(tenantId, runnerId, ct, user.IsPlatformAdmin);
        if (runner.IsPlatformStation() && !user.IsPlatformAdmin)
        {
            return new RunnerMetricsResponse(runnerId, null, []);
        }
        var since = clock.GetUtcNow() - window;
        var points = await db.MetricPoints.AsNoTracking().Where(x => x.RunnerId == runnerId && x.At >= since)
            .OrderBy(x => x.At).ToListAsync(ct);
        var series = points.Select(x => new MetricPointView(x.At, x.Cpu * 100, x.Mem * 100, UsedBytes(x.Mem, runner.MemTotalBytes), x.DiskFree, x.Running,
            runner.MemTotalBytes, null, runner.DiskTotalBytes)).ToList();
        var current = runner.LastSeenAt is { } lastSeen && RunnerView.LoadOf(runner) is { } load
            ? new MetricPointView(lastSeen, load.Cpu * 100, load.Mem * 100, load.MemUsedBytes, load.DiskFree, load.Running,
                load.MemTotalBytes, load.DiskUsedBytes, load.DiskTotalBytes, load.CpuCount)
            : null;
        return new RunnerMetricsResponse(runnerId, current, series);
    }

    private static long? UsedBytes(double fraction, long? total) => total is null ? null : (long)(fraction * total.Value);
}
