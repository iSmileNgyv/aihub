using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features;

internal sealed class AgentVersionQuery(AgentsDbContext db, IAuthorizer authorizer, DefaultAgentProvisioner provisioner) : IAgentVersionQuery, IAgentDirectory
{
    public async Task<string?> DefaultAgentIdAsync(Subject caller, CancellationToken cancellationToken) =>
        await FirstVisibleAsync(caller, cancellationToken) is { } id
            ? id
            : await CreateFromAccountsAsync(caller, cancellationToken);

    private async Task<string?> CreateFromAccountsAsync(Subject caller, CancellationToken ct)
    {
        await provisioner.EnsureForCallerAsync(caller, ct);
        return await FirstVisibleAsync(caller, ct);
    }

    private async Task<string?> FirstVisibleAsync(Subject caller, CancellationToken cancellationToken)
    {
        var visible = await authorizer.VisibleIdsAsync(caller, AgentPermissions.Use, AgentPermissions.Resource, cancellationToken);
        var query = db.ActiveAgents(caller.TenantId).AsNoTracking();
        if (!visible.All)
        {
            var ids = visible.Ids.ToArray();
            query = query.Where(x => ids.Contains(x.Id));
        }

        return await query.OrderBy(x => x.Id).Select(x => x.Id).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<AgentVersionDefinition?> CurrentAsync(Subject caller, string agentId, CancellationToken cancellationToken)
    {
        if (!await authorizer.CanAsync(caller, AgentPermissions.Use, new ResourceRef(AgentPermissions.Resource, agentId), cancellationToken))
        {
            throw Problems.Forbidden("Forbidden", "You cannot use this agent.");
        }

        var version = await db.CurrentVersions(caller.TenantId).Where(x => x.Agent.Id == agentId)
            .Select(x => new { x.Version.Number, x.Version.Definition }).SingleOrDefaultAsync(cancellationToken);
        return version is null ? null : new AgentVersionDefinition(version.Number,
            JsonSerializer.Deserialize<JsonElement>(version.Definition));
    }
}
