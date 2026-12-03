using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Plugins.Contracts;

/// <summary>Hook event names a plugin can subscribe to (see contracts/plugins/PLUGINS.md).</summary>
public static class HookEvents
{
    public const string AgentRunBefore = "agent.run.before";
    public const string TaskPreviewBefore = "task.preview.before";
    public const string CommandBefore = "agent.command.before";
    public const string FileBeforeWrite = "agent.file.before_write";
    public const string FileAfterWrite = "agent.file.after_write";
    public const string TaskStarted = "task.started";
    public const string TaskFinished = "task.finished";
    public const string PullRequestOpened = "pr.opened";
    public const string PullRequestMerged = "pr.merged";
    public const string DeployBefore = "deploy.before";
    public const string DeployAfter = "deploy.after";
    public const string ProjectAdded = "project.added";

    public static readonly IReadOnlyList<string> All =
    [
        AgentRunBefore, TaskPreviewBefore, CommandBefore, FileBeforeWrite, FileAfterWrite, TaskStarted, TaskFinished, PullRequestOpened, PullRequestMerged, DeployBefore, DeployAfter, ProjectAdded,
    ];

    /// <summary>Events whose plugin answer changes what the platform does.</summary>
    public static bool IsGate(string name) => name is AgentRunBefore or TaskPreviewBefore or CommandBefore or FileBeforeWrite or FileAfterWrite or DeployBefore;
}

public enum HookDecision
{
    Allow,
    Revert,
    Deny,
}

/// <summary>One hook occurrence. <paramref name="IdempotencyKey"/> should be stable per real-world event (e.g. <c>task_x:file:path:sha</c>); null generates one.</summary>
public sealed record HookRequest(string TenantId, string? ProjectId, string Event, JsonElement Data, string? IdempotencyKey = null, string? UserId = null);

public sealed record HookPluginResult(string PluginId, HookDecision Decision, string? Reason, string Status, bool ApplyPreview = false, bool RestrictWorkspace = false);

/// <summary>The combined result: <c>deny</c> beats <c>revert</c> beats <c>allow</c>; <see cref="Reason"/> is from the deciding plugin.</summary>
public sealed record HookOutcome(HookDecision Decision, string? Reason, string? PluginId, IReadOnlyList<HookPluginResult> Results)
{
    public static HookOutcome Allowed { get; } = new(HookDecision.Allow, null, null, []);

    public bool IsAllowed => Decision == HookDecision.Allow;
}

/// <summary>Calls the enabled plugins' hooks for a tenant/project (HMAC signed HTTP, timeout, retry, audit). Never throws for plugin faults.</summary>
public interface IPluginHooks
{
    Task<HookOutcome> DispatchAsync(HookRequest request, CancellationToken cancellationToken);
}

public sealed record PluginMcpServer(string PluginId, string Key, string Url, IReadOnlyList<string> Tools, IReadOnlyDictionary<string, string> Headers);

/// <summary>What plugins add to an agent run of a project: prompt text and MCP servers.</summary>
public sealed record PluginAgentExtensions(string Instructions, IReadOnlyList<PluginMcpServer> McpServers)
{
    public static PluginAgentExtensions None { get; } = new(string.Empty, []);
}

public sealed record PluginRunScope(string TaskId, string UserId, DateTimeOffset ExpiresAt, string Mode);

public interface IPluginAgentExtensions
{
    Task<PluginAgentExtensions> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken);

    Task<PluginAgentExtensions> GetAsync(string tenantId, string projectId, PluginRunScope scope, CancellationToken cancellationToken) =>
        GetAsync(tenantId, projectId, cancellationToken);
}

/// <summary>Called when a project is removed (archived) so plugin data tied to it does not linger.</summary>
public interface IPluginProjectLifecycle
{
    Task ProjectRemovedAsync(string tenantId, string projectId, CancellationToken cancellationToken);
}

public sealed record PluginDeployTargetInfo(string Type, string Label, string PluginId);

public sealed record PluginDeployRequest(string TenantId, string ProjectId, string DeploymentId, string EnvironmentId, string EnvironmentKind,
    string Target, string RefType, string RefName, string? Commit, bool Rollback,
    string? UserId = null, string? TaskId = null, System.Text.Json.JsonElement? Input = null);

public sealed record PluginDeployResult(bool Succeeded, string? Url, string? Error, IReadOnlyList<string> Log);

/// <summary>Deploy target types registered by plugins; <c>target_id</c> of an environment is <c>plugin:&lt;type&gt;</c>.</summary>
public interface IPluginDeployTargets
{
    public const string Prefix = "plugin:";

    Task<IReadOnlyList<PluginDeployTargetInfo>> ListAsync(string tenantId, string projectId, CancellationToken cancellationToken);

    /// <summary>Null when no enabled plugin of the project provides the type.</summary>
    Task<PluginDeployResult?> DeployAsync(PluginDeployRequest request, CancellationToken cancellationToken);
}

public static class PluginPermissions
{
    public const string Module = "plugins";

    public static readonly PermissionKey Read = new("plugins.read");
    public static readonly PermissionKey Manage = new("plugins.manage");
    public static readonly PermissionKey InvokeAction = new("plugins.actions.invoke");
    public static readonly PermissionKey SensitiveAction = new("plugins.actions.sensitive");

    public static ModuleAuthorizationManifest Manifest { get; } = new(
        Module,
        [
            new(Read, "List plugins and their settings schema", RoleSet.Everyone),
            new(Manage, "Install, enable and configure plugins for the tenant", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(InvokeAction, "Invoke delegated project plugin actions", RoleSet.Administrators),
            new(SensitiveAction, "Run a plugin action flagged sensitive (always needs the second factor)", RoleSet.Collaborators, AlwaysRequiresStepUp: true),
        ],
        []);
}

/// <summary>Workspace directories declared by the plugins enabled for a project.</summary>
public interface IPluginWorkspacePaths
{
    Task<IReadOnlyList<string>> GetTrackedPathsAsync(string tenantId, string projectId, CancellationToken ct);
}
