using AiHub.Modules.Tenancy.Contracts;
using AiHub.BuildingBlocks.Authorization;
using Iso.Access;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Authorization;

/// <summary>A grant that applies to the user, directly or through one of their tenant roles.</summary>
internal sealed record GrantEntry(string Id, string ResourceType, string ResourceId, string Role, string Via, bool Indirect);

/// <summary>Everything the decision rule needs about one user in one tenant at one version.</summary>
internal sealed record AccessSnapshot(
    long Version,
    bool IsMember,
    IReadOnlyList<string> RoleIds,
    IReadOnlyDictionary<string, IReadOnlySet<string>> RolePermissions,
    IReadOnlySet<string> Permissions,
    IReadOnlyList<GrantEntry> Grants)
{
    public static AccessSnapshot NotMember(long version) => new(
        version, false, [], new Dictionary<string, IReadOnlySet<string>>(), new HashSet<string>(), []);
}

/// <summary>
/// Loads (and per-request memoizes) <see cref="AccessSnapshot"/>s. The tenant version is read first, then the data,
/// and the cache key contains the version, so a role/grant/membership change makes older entries unreachable.
/// </summary>
internal sealed class AccessSnapshotProvider(TenancyDbContext db, PermissionCatalog catalog, IPermissionCache cache)
{
    private readonly Dictionary<string, Task<long>> versions = [];
    private readonly Dictionary<(string Tenant, string User), Task<AccessSnapshot>> snapshots = [];

    /// <summary>Forgets per-request memoized state after this request changed roles, grants or memberships.</summary>
    public void Invalidate()
    {
        versions.Clear();
        snapshots.Clear();
    }

    public Task<long> VersionAsync(string tenantId, CancellationToken ct)
    {
        if (!versions.TryGetValue(tenantId, out var task))
        {
            task = LoadVersionAsync(tenantId, ct);
            versions[tenantId] = task;
        }

        return task;
    }

    public Task<AccessSnapshot> GetAsync(string tenantId, string userId, CancellationToken ct)
    {
        if (!snapshots.TryGetValue((tenantId, userId), out var task))
        {
            task = LoadAsync(tenantId, userId, ct);
            snapshots[(tenantId, userId)] = task;
        }

        return task;
    }

    private async Task<long> LoadVersionAsync(string tenantId, CancellationToken ct) =>
        await db.Tenants.AsNoTracking().Where(t => t.Id == tenantId)
            .Select(t => (long?)t.AuthzVersion).FirstOrDefaultAsync(ct) ?? 0;

    private async Task<AccessSnapshot> LoadAsync(string tenantId, string userId, CancellationToken ct)
    {
        var version = await VersionAsync(tenantId, ct);
        if (version == 0)
        {
            return AccessSnapshot.NotMember(0);
        }

        return await cache.GetOrCreateAsync($"access:{tenantId}:{version}:{userId}",
            token => BuildAsync(tenantId, userId, version, token), TenancyConstants.SnapshotTtl, ct);
    }

    private async Task<AccessSnapshot> BuildAsync(string tenantId, string userId, long version, CancellationToken ct)
    {
        var memberId = await db.Members.AsNoTracking()
            .Where(m => m.TenantId == tenantId && m.UserId == userId && m.Status == MemberStatus.Active)
            .Select(m => m.Id).FirstOrDefaultAsync(ct);
        if (memberId is null)
        {
            return AccessSnapshot.NotMember(version);
        }

        var roleIds = await db.MemberRoles.AsNoTracking().Where(r => r.MemberId == memberId)
            .Select(r => r.RoleId).OrderBy(r => r).ToListAsync(ct);

        var custom = roleIds.Where(r => !BuiltInRoles.IsBuiltIn(r)).ToList();
        var customPermissions = custom.Count == 0
            ? []
            : await db.Roles.AsNoTracking().Where(r => r.TenantId == tenantId && custom.Contains(r.Id))
                .ToDictionaryAsync(r => r.Id, r => r.Permissions, ct);

        var rolePermissions = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var roleId in roleIds)
        {
            rolePermissions[roleId] = catalog.BuiltInRolePermissions(roleId)
                ?? (customPermissions.TryGetValue(roleId, out var permissions)
                    ? permissions.Where(catalog.IsKnown).SelectMany(TenancyPermissions.Members.Expand).ToHashSet(StringComparer.Ordinal)
                    : new HashSet<string>());
        }

        var union = RoleMatrix.OperationsFor(rolePermissions.Values).ToHashSet(StringComparer.Ordinal);

        var userKind = SubjectKinds.User;
        var roleKind = SubjectKinds.Role;
        var rows = await db.Grants.AsNoTracking()
            .Where(g => g.TenantId == tenantId
                        && ((g.SubjectType == userKind && g.SubjectId == userId)
                            || (g.SubjectType == roleKind && roleIds.Contains(g.SubjectId))))
            .ToListAsync(ct);
        var grants = rows.Select(g => new GrantEntry(g.Id, g.ResourceType, g.ResourceId, g.Role, $"{g.SubjectType}:{g.SubjectId}", g.SubjectType == SubjectKinds.Role)).ToList();

        return new AccessSnapshot(version, true, roleIds, rolePermissions, union, grants);
    }
}
