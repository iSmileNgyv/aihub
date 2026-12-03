using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using AiHub.Modules.Models.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Agents.Features;

internal static class AgentRoutes
{
    public const string Collection = "/agents";
    public const string Id = "agent_id";
    public const string Item = Collection + "/{" + Id + "}";

    public static ValueTask<ResourceRef?> ResourceAsync(EndpointFilterInvocationContext context) =>
        ValueTask.FromResult<ResourceRef?>(new ResourceRef(AgentPermissions.Resource,
            (string)context.HttpContext.GetRouteValue(Id)!));
}

internal sealed class AgentScope(ICurrentTenant tenant, ICurrentUser user, IModelAccountAccess accounts)
{
    public async Task<Subject> CallerAsync(CancellationToken ct) =>
        Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);

    public async Task ValidateAccountAsync(Subject caller, AgentInput input, CancellationToken ct)
    {
        var engine = input.Engine!;
        if (engine.AccountId is { } id && !await accounts.CanUseAsync(caller, id, engine.Provider!, ct))
        {
            throw Problems.Validation(new Dictionary<string, string[]>
            {
                ["engine.account_id"] = ["Choose an available account for the selected provider."],
            });
        }
    }
}

internal sealed record AgentResponse : AgentInput
{
    private const string CustomSource = "custom";

    private AgentResponse(AgentInput definition, Agent agent, AgentVersion version) : base(definition)
    {
        Id = agent.Id;
        Version = version.Number;
        CreatedAt = agent.CreatedAt;
        UpdatedAt = version.CreatedAt;
    }

    public string Id { get; }
    public int Version { get; }
    public string Source { get; } = CustomSource;
    public DateTimeOffset CreatedAt { get; }
    public DateTimeOffset UpdatedAt { get; }

    public static AgentResponse From(AgentSnapshot snapshot) =>
        new(JsonSerializer.Deserialize<AgentInput>(snapshot.Version.Definition, JsonOptions)!,
            snapshot.Agent, snapshot.Version);
}
