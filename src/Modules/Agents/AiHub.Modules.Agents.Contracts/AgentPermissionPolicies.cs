namespace AiHub.Modules.Agents.Contracts;

public static class PermissionActions
{
    public const string Allow = "allow";
    public const string Ask = "ask";
    public const string Never = "never";
    public const string ManualSource = "manual";
    public const string ApprovalSource = "approval";
}

public sealed record CommandRuleView(string Id, string Pattern, string Action, string Source, DateTimeOffset CreatedAt);

/// <summary>Agent permission policy: a default action per category plus ordered command rules (first match wins).</summary>
public sealed record AgentPermissionPolicy(string? ProjectId, IReadOnlyDictionary<string, string> Categories,
    IReadOnlyList<CommandRuleView> Rules);

public interface IAgentPermissionPolicies
{
    /// <summary>The project's override when it has one, otherwise the tenant default, otherwise the built-in defaults.</summary>
    Task<AgentPermissionPolicy> GetEffectiveAsync(string tenantId, string? projectId, CancellationToken cancellationToken);

    /// <summary>Appends a rule to the project's (or the tenant's) policy; a project policy starts as a copy of the effective one.</summary>
    Task AddRuleAsync(string tenantId, string? projectId, string pattern, string action, string source, CancellationToken cancellationToken);
}
