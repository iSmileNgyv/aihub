using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features.ListAgents;

internal sealed class ListAgentsEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(AgentRoutes.Collection,
                async (string? cursor, int? limit, ListAgentsHandler handler, CancellationToken ct) =>
                    TypedResults.Ok(await handler.ListAsync(PageRequest.Create(cursor, limit), ct)))
            .RequirePermission(AgentPermissions.List)
            .WithName("getAgents").WithTags(AgentsModule.Tag);
}

internal sealed class ListAgentsHandler(AgentsDbContext db, AgentScope scope, IAuthorizer authorizer)
{
    public async Task<CursorPage<AgentResponse>> ListAsync(PageRequest page, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var visible = await authorizer.VisibleIdsAsync(caller, AgentPermissions.Read, AgentPermissions.Resource, ct);
        var query = db.CurrentVersions(caller.TenantId).AsNoTracking();
        if (!visible.All)
        {
            var ids = visible.Ids.ToArray();
            query = query.Where(x => ids.Contains(x.Agent.Id));
        }

        if (page.After is { } after)
        {
            query = query.Where(x => string.Compare(x.Agent.Id, after) > 0);
        }

        var fetched = await query.OrderBy(x => x.Agent.Id).Take(page.FetchSize).ToListAsync(ct);
        return CursorPage.From(fetched.Select(AgentResponse.From).ToList(), page.Limit, x => x.Id);
    }
}
