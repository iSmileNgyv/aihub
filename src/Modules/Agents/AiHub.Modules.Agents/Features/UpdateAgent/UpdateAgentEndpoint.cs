using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features.UpdateAgent;

internal sealed class UpdateAgentEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPatch(AgentRoutes.Item, async ([FromRoute(Name = AgentRoutes.Id)] string id, AgentInput input,
                UpdateAgentHandler handler, CancellationToken ct) => TypedResults.Ok(await handler.UpdateAsync(id, input, ct)))
            .RequirePermission(AgentPermissions.Update, AgentRoutes.ResourceAsync)
            .WithValidation<AgentInput>()
            .WithName("patchAgents").WithTags(AgentsModule.Tag);
}

internal sealed class UpdateAgentHandler(AgentsDbContext db, AgentScope scope, TimeProvider clock)
{
    public async Task<AgentResponse> UpdateAsync(string id, AgentInput input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.ValidateAccountAsync(caller, input, ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var agent = await db.LockActiveAgentAsync(caller.TenantId, id, ct);
        var version = new AgentVersion
        {
            AgentId = agent.Id,
            Number = agent.CurrentVersion + 1,
            Definition = JsonSerializer.Serialize(input, AgentInput.JsonOptions),
            CreatedAt = AgentVersion.ReadTimestamp(clock),
        };
        db.Versions.Add(version);
        agent.CurrentVersion = version.Number;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return AgentResponse.From(new AgentSnapshot { Agent = agent, Version = version });
    }
}
