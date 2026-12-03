using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Features.Vps;
using Microsoft.Extensions.Options;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Runners.Features.ListRunners;

internal sealed class ListRunnersEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(RunnerRoutes.Collection, async (ListRunnersHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ListAsync(ct)))
            .RequirePermission(RunnerPermissions.Read)
            .WithName("getRunners").WithTags(RunnersModule.Tag);
}

internal sealed class ListRunnersHandler(RunnersDbContext db, ICurrentTenant tenant, ICurrentUser user, RunnerConnections connections, IOptions<VpsOptions> vps)
{
    public async Task<RunnerView[]> ListAsync(CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var platformIds = vps.Value.PlatformRunnerIds;
        var admin = user.IsPlatformAdmin;
        var scope = db.Runners.AsNoTracking().VisibleCandidates(tenantId);
        var rows = await scope.Where(x =>
            x.Kind != RunnerProtocol.HostKind && x.Kind != RunnerProtocol.HandKind && (admin || (x.TenantId != PlatformStationScope.OwnerId && !platformIds.Contains(x.Id))))
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
        return rows.Select(x => RunnerView.From(x, connections.IsOnline(x.Id), x.IsPlatformStation())).ToArray();
    }
}
