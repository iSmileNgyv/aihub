using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using AiHub.Modules.Tenancy.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features.CreateAgent;

internal sealed class CreateAgentEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost(AgentRoutes.Collection, async (AgentInput input, CreateAgentHandler handler, CancellationToken ct) =>
                TypedResults.Created((string?)null, await handler.CreateAsync(input, ct)))
            .RequirePermission(AgentPermissions.Create)
            .WithTenantIdempotency()
            .WithValidation<AgentInput>()
            .WithName("postAgents").WithTags(AgentsModule.Tag);
}

internal sealed class CreateAgentHandler(
    AgentsDbContext db, AgentScope scope, IPrefixedIdGenerator ids, TimeProvider clock, IResourceOwnership ownership)
{
    private const string IdPrefix = "agt";

    public async Task<AgentResponse> CreateAsync(AgentInput input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.ValidateAccountAsync(caller, input, ct);
        var now = AgentVersion.ReadTimestamp(clock);
        var agent = new Agent { Id = ids.Create(IdPrefix), TenantId = caller.TenantId, CreatedAt = now, CurrentVersion = 1 };
        var version = new AgentVersion
        {
            AgentId = agent.Id,
            Number = agent.CurrentVersion,
            Definition = JsonSerializer.Serialize(input, AgentInput.JsonOptions),
            CreatedAt = now,
        };

        await ownership.CreateAsync(new ResourceRef(AgentPermissions.Resource, agent.Id),
            AgentPermissions.OwnerRole, async (transaction, token) =>
            {
                db.Database.SetDbConnection(transaction.Connection!);
                await using var enlistment = await db.Database.UseTransactionAsync(transaction, token);
                db.Agents.Add(agent);
                db.Versions.Add(version);
                await db.SaveChangesAsync(token);
            }, ct);

        return AgentResponse.From(new AgentSnapshot { Agent = agent, Version = version });
    }
}
