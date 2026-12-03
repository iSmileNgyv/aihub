using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features.GetAgent;

internal sealed class GetAgentEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(AgentRoutes.Item, async ([FromRoute(Name = AgentRoutes.Id)] string id,
                AgentsDbContext db, AgentScope scope, CancellationToken ct) =>
            {
                var caller = await scope.CallerAsync(ct);
                var snapshot = await db.CurrentVersions(caller.TenantId).AsNoTracking()
                    .SingleOrDefaultAsync(x => x.Agent.Id == id, ct) ?? throw Problems.NotFound("Agent not found");
                return TypedResults.Ok(AgentResponse.From(snapshot));
            })
            .RequirePermission(AgentPermissions.Read, AgentRoutes.ResourceAsync)
            .WithName("getAgentsById").WithTags(AgentsModule.Tag);
}
