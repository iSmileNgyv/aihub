using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Agents.Persistence;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Tenancy.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Agents.Features;

/// <summary>
/// Creates the default agent (provider's default model, built-in permission policy, no pinned account so any
/// account of the provider is used) for workspaces that have an account but no agent for its provider.
/// </summary>
internal sealed class DefaultAgentProvisioner(
    AgentsDbContext db, IPrefixedIdGenerator ids, TimeProvider clock, IResourceOwnership ownership, IModelAccountCatalog catalog)
    : IDefaultAgents
{
    private const string IdPrefix = "agt";

    private sealed record Template(string Name, string Kind, string Model);

    private static readonly Dictionary<string, Template> Templates = new(StringComparer.Ordinal)
    {
        [ModelProviders.ClaudeCode] = new("Claude Code", ModelEngineKinds.Cli, "claude-sonnet-5-5"),
        [ModelProviders.Codex] = new("Codex", ModelEngineKinds.Cli, "gpt-5-codex"),
        [ModelProviders.Gemini] = new("Gemini CLI", ModelEngineKinds.Cli, "gemini-2.5-pro"),
        [ModelProviders.Anthropic] = new("Claude (API)", ModelEngineKinds.Api, "claude-sonnet-5-5"),
        [ModelProviders.OpenAi] = new("OpenAI (API)", ModelEngineKinds.Api, "gpt-5"),
        [ModelProviders.Google] = new("Gemini (API)", ModelEngineKinds.Api, "gemini-2.5-pro"),
    };

    public async Task EnsureForProviderAsync(Subject caller, string provider, CancellationToken ct)
    {
        if (Templates.TryGetValue(provider, out var template) && !await HasAgentAsync(caller.TenantId, provider, ct))
        {
            var (agent, version) = Build(caller.TenantId, template, provider);
            await ownership.CreateAsync(new ResourceRef(AgentPermissions.Resource, agent.Id), AgentPermissions.OwnerRole,
                async (transaction, token) =>
                {
                    db.Database.SetDbConnection(transaction.Connection!);
                    await using var enlistment = await db.Database.UseTransactionAsync(transaction, token);
                    db.Agents.Add(agent);
                    db.Versions.Add(version);
                    await db.SaveChangesAsync(token);
                }, ct);
        }
    }

    /// <summary>Lazy path (also without an HTTP request): the caller has accounts but no agent yet. Tenant roles grant use, so no resource grant is written.</summary>
    public async Task EnsureForCallerAsync(Subject caller, CancellationToken ct)
    {
        var accounts = await catalog.ListTenantAccountsAsync(caller.TenantId, ct);
        foreach (var provider in accounts.Where(x => x.OwnerUserId is null || x.OwnerUserId == caller.Id).Select(x => x.Provider).Distinct())
        {
            await AddWithoutGrantAsync(caller.TenantId, provider, ct);
        }
    }

    /// <summary>Startup backfill for accounts that existed before default agents did. Tenant roles already grant use, so no resource grant is written.</summary>
    public async Task BackfillAsync(CancellationToken ct)
    {
        var accounts = await catalog.ListTenantAccountsAsync(null, ct);
        foreach (var pair in accounts.Select(x => (x.TenantId, x.Provider)).Distinct())
        {
            await AddWithoutGrantAsync(pair.TenantId, pair.Provider, ct);
        }
    }

    private async Task AddWithoutGrantAsync(string tenantId, string provider, CancellationToken ct)
    {
        if (Templates.TryGetValue(provider, out var template) && !await HasAgentAsync(tenantId, provider, ct))
        {
            var (agent, version) = Build(tenantId, template, provider);
            db.Agents.Add(agent);
            db.Versions.Add(version);
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<bool> HasAgentAsync(string tenantId, string provider, CancellationToken ct)
    {
        var definitions = await db.CurrentVersions(tenantId).AsNoTracking().Select(x => x.Version.Definition).ToListAsync(ct);
        return definitions.Any(definition =>
        {
            using var document = JsonDocument.Parse(definition);
            return document.RootElement.TryGetProperty("engine", out var engine)
                && engine.TryGetProperty("provider", out var name) && name.GetString() == provider;
        });
    }

    private (Agent Agent, AgentVersion Version) Build(string tenantId, Template template, string provider)
    {
        var now = AgentVersion.ReadTimestamp(clock);
        var agent = new Agent { Id = ids.Create(IdPrefix), TenantId = tenantId, CreatedAt = now, CurrentVersion = 1 };
        var input = new AgentInput
        {
            Name = template.Name,
            Description = "Created automatically from your account. Edit it only if you want custom instructions or a different model.",
            Instructions = string.Empty,
            Engine = new AgentEngine(template.Kind, provider, template.Model, null, null),
        };
        var version = new AgentVersion
        {
            AgentId = agent.Id,
            Number = 1,
            Definition = JsonSerializer.Serialize(input, AgentInput.JsonOptions),
            CreatedAt = now,
        };
        return (agent, version);
    }
}
