namespace AiHub.BuildingBlocks.Authorization;

public enum DecisionReason
{
    NotMember,
    TenantRole,
    ResourceGrant,
    PlatformAdmin,
    NoAccess,
    Unsupported,
}

/// <summary>The outcome of <see cref="IAuthorizer"/>, with a human-readable explanation of why.</summary>
public sealed record Decision(bool Allowed, DecisionReason Reason, string? Via = null);

/// <summary>Resource ids a subject may see: everything, or an explicit set.</summary>
public sealed record VisibleResources(bool All, IReadOnlySet<string> Ids)
{
    public static VisibleResources Everything { get; } = new(true, new HashSet<string>());

    public static VisibleResources Nothing { get; } = new(false, new HashSet<string>());

    public bool Contains(string id) => All || Ids.Contains(id);
}

/// <summary>What a subject can do right now (<c>GET /me/permissions</c>).</summary>
public sealed record PermissionSource(string Permission, string Source, string? RoleId = null,
    string? GrantId = null, string? ResourceRole = null, string? Via = null);

public sealed record AccessReport(
    bool IsMember,
    bool PlatformAdmin,
    long Version,
    IReadOnlyList<string> RoleIds,
    IReadOnlyList<string> TenantPermissions,
    IReadOnlyList<string> ResourceRoles,
    IReadOnlyList<string> ResourcePermissions)
{
    public IReadOnlyList<PermissionSource> Sources { get; init; } = [];
}

/// <summary>
/// The single decision point. Rule: not a member -> deny; a tenant role grants it -> allow (also on resources);
/// otherwise a grant (to the user or to one of their roles) whose resource role contains it -> allow; else deny.
/// Permissions only add up; there is no deny rule.
/// </summary>
public interface IAuthorizer
{
    Task<bool> CanAsync(Subject subject, PermissionKey permission, ResourceRef? resource, CancellationToken cancellationToken);

    Task<Decision> ExplainAsync(Subject subject, PermissionKey permission, ResourceRef? resource, CancellationToken cancellationToken);

    /// <summary>Ids of <paramref name="resourceType"/> resources the subject has <paramref name="permission"/> on; use to filter list queries.</summary>
    Task<VisibleResources> VisibleIdsAsync(Subject subject, PermissionKey permission, string resourceType, CancellationToken cancellationToken);

    Task<AccessReport> ReportAsync(Subject subject, ResourceRef? resource, CancellationToken cancellationToken, bool explain = false);
}

/// <summary>Tenant membership lookups needed to resolve the current tenant; implemented by the tenancy module.</summary>
public interface IMembershipDirectory
{
    Task<bool> IsActiveMemberAsync(string tenantId, string userId, CancellationToken cancellationToken);

    Task<bool> TenantExistsAsync(string tenantId, CancellationToken cancellationToken);

    Task<IReadOnlyList<string>> ActiveTenantIdsAsync(string userId, CancellationToken cancellationToken);
}

/// <summary>Platform administrators (outside tenants; every action is audited).</summary>
public interface IPlatformAdmins
{
    bool IsPlatformAdmin(string userId);
}

public sealed record PlatformAuditEntry(
    string UserId, string? TenantId, string Action, string? Resource, string? Method, string? Path, string? TraceId);

/// <summary>Append-only audit log of platform admin actions.</summary>
public interface IPlatformAuditLog
{
    Task RecordAsync(PlatformAuditEntry entry, CancellationToken cancellationToken);
}

/// <summary>Cache seam for authorization snapshots; keys include the tenant version, so stale entries are never read.</summary>
public interface IPermissionCache
{
    Task<T> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, TimeSpan ttl, CancellationToken cancellationToken)
        where T : class;
}

/// <summary>Platform admin configuration.</summary>
public sealed class PlatformOptions
{
    public const string SectionName = "Platform";

    /// <summary>User ids (token <c>sub</c>) of platform admins.</summary>
    public string[] AdminUserIds { get; set; } = [];
}

internal sealed class ConfiguredPlatformAdmins(Microsoft.Extensions.Options.IOptionsMonitor<PlatformOptions> options) : IPlatformAdmins
{
    public bool IsPlatformAdmin(string userId) => options.CurrentValue.AdminUserIds.Contains(userId, StringComparer.Ordinal);
}

internal sealed class InMemoryPermissionCache(Microsoft.Extensions.Caching.Memory.IMemoryCache cache) : IPermissionCache
{
    public async Task<T> GetOrCreateAsync<T>(string key, Func<CancellationToken, Task<T>> factory, TimeSpan ttl,
        CancellationToken cancellationToken)
        where T : class
    {
        if (cache.TryGetValue(key, out var hit) && hit is T typed)
        {
            return typed;
        }

        var value = await factory(cancellationToken);
        Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(cache, key, value, ttl);
        return value;
    }
}
