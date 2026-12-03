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

namespace AiHub.Modules.Runners.Features.RevokeRunner;

internal sealed class RevokeRunnerEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapDelete(RunnerRoutes.Item, async (string runner_id, RevokeRunnerHandler handler, CancellationToken ct) =>
            {
                await handler.RevokeAsync(runner_id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(RunnerPermissions.Revoke)
            .WithName("deleteRunners").WithTags(RunnersModule.Tag);
}

/// <summary>Revokes the runner: the open connection closes with 4401 right away and <c>auth</c> never passes again.</summary>
internal sealed class RevokeRunnerHandler(
    RunnersDbContext db, ICurrentTenant tenant, ICurrentUser user, RunnerConnections connections, RunnerNotifier notifier, TimeProvider clock)
{
    public async Task RevokeAsync(string runnerId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var row = await db.Runners.VisibleCandidates(tenantId)
            .SingleOrDefaultAsync(x => x.Id == runnerId && (user.IsPlatformAdmin || x.TenantId != PlatformStationScope.OwnerId), ct)
            ?? throw Problems.NotFound("Runner not found");
        if (row.RevokedAt is null)
        {
            row.RevokedAt = clock.GetUtcNow();
            await db.SaveChangesAsync(ct);
        }

        var connection = connections.Find(runnerId);
        if (connection is not null)
        {
            await connection.CloseAsync(RunnerProtocol.CloseCode.Unauthorized, "revoked");
        }

        await notifier.StatusChangedAsync(row, false, ct);
    }
}
