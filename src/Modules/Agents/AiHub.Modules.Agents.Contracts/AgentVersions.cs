using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Agents.Contracts;

public sealed record AgentVersionDefinition(int Number, JsonElement Definition);

public interface IAgentVersionQuery
{
    Task<AgentVersionDefinition?> CurrentAsync(Subject caller, string agentId, CancellationToken cancellationToken);
}

public interface IAgentDirectory
{
    /// <summary>The agent a feature without its own agent choice should use: the tenant's first agent the caller may use, or <c>null</c> when none is configured.</summary>
    Task<string?> DefaultAgentIdAsync(Subject caller, CancellationToken cancellationToken);
}

/// <summary>Keeps the "an account is all you need" promise: an agent exists for every provider the workspace has an account for.</summary>
public interface IDefaultAgents
{
    /// <summary>Creates the default agent for <paramref name="provider"/> when the workspace has none for it (idempotent).</summary>
    Task EnsureForProviderAsync(Subject caller, string provider, CancellationToken cancellationToken);
}
