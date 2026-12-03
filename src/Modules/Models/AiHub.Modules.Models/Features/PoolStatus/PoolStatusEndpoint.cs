using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Models.Features.PoolStatus;

internal sealed class PoolStatusEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(ModelAccountRoutes.PoolStatus, async (string? project_id, PoolStatusHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(project_id, ct)))
            .RequirePermission(ModelPermissions.List)
            .WithName("getModelAccountsPoolStatus").WithTags(ModelsModule.Tag);
}

internal sealed record PoolStatusResponse(bool Available, string? ReasonCode, string? Reason, string[] Engines);

/// <summary>Tells a workspace whether it may use the shared agent pool right now (blocked, quota) and for which engines.</summary>
internal sealed class PoolStatusHandler(ModelsDbContext db, ICurrentTenant tenant, ICurrentUser user, ModelCredentialResolver resolver, TimeProvider clock)
{
    public async Task<PoolStatusResponse> GetAsync(string? projectId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var now = clock.GetUtcNow();
        var engines = await db.Accounts.Where(x => x.TenantId == null && (x.Status == ModelAccountStatuses.Active
                || (x.Status == ModelAccountStatuses.RateLimited && x.RateLimitedUntil <= now)))
            .Select(x => x.Provider).Distinct().OrderBy(x => x).ToArrayAsync(ct);
        var (plan, denied) = await resolver.PoolAccessAsync(Subject.ForUser(tenantId, user.UserId), projectId, now, ct);
        var allowed = denied is null ? engines.Intersect(plan!.Engines, StringComparer.Ordinal).ToArray() : [];
        return new(allowed.Length > 0, denied?.Code, denied?.Reason, allowed);
    }
}
