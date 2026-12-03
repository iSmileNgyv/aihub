using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features.ArchiveAgent;

internal sealed class ArchiveAgentEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapDelete(AgentRoutes.Item, async ([FromRoute(Name = AgentRoutes.Id)] string id,
                AgentsDbContext db, AgentScope scope, TimeProvider clock, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                var agent = await db.LockActiveAgentAsync(caller.TenantId, id, ct);
                agent.ArchivedAt = clock.GetUtcNow();
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(AgentPermissions.Archive, AgentRoutes.ResourceAsync)
            .WithName("deleteAgents").WithTags(AgentsModule.Tag);
}
