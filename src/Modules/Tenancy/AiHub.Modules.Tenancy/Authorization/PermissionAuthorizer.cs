using Iso.Access;
using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Tenancy.Authorization;

/// <summary>The decision point, implementing the rule in <c>contracts/authz/AUTHZ.md</c>.</summary>
internal sealed class PermissionAuthorizer(AccessSnapshotProvider snapshots, PermissionCatalog catalog, IPlatformAdmins admins)
    : IAuthorizer, IAccessEvaluator
{
    public async Task<bool> CanAsync(Subject subject, PermissionKey permission, ResourceRef? resource, CancellationToken ct) =>
        (await ExplainAsync(subject, permission, resource, ct)).Allowed;

    public async Task<Decision> ExplainAsync(Subject subject, PermissionKey permission, ResourceRef? resource, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (subject.Kind != SubjectKind.User)
        {
            // API-key scopes and role subjects are not evaluated yet.
            return new Decision(false, DecisionReason.Unsupported, $"{subject.Kind.ToWire()} subjects are not supported yet");
        }

        if (catalog.Operations.FirstOrDefault(operation => operation.Code == permission.Code) is { PlatformScoped: true })
        {
            return new Decision(false, DecisionReason.NoAccess);
        }

        var snapshot = await snapshots.GetAsync(subject.TenantId, subject.Id, ct);
        var platformAdmin = snapshot.Version > 0 && admins.IsPlatformAdmin(subject.Id);

        // 1. Not a member -> deny.
        if (!snapshot.IsMember)
        {
            return platformAdmin
                ? new Decision(true, DecisionReason.PlatformAdmin, "platform admin")
                : new Decision(false, DecisionReason.NotMember);
        }

        // 2. A tenant role gives the permission (also on every resource).
        var role = RoleMatrix.GrantingRole(snapshot.RolePermissions, permission.Code);
        if (role is not null)
        {
            return new Decision(true, DecisionReason.TenantRole, $"tenant role {role}");
        }

        // 3. A grant (to the user or one of their roles) whose resource role contains the permission.
        if (resource is { } target)
        {
            foreach (var grant in snapshot.Grants)
            {
                if (grant.ResourceType == target.Type && grant.ResourceId == target.Id
                    && catalog.ResourceRolePermissions(grant.ResourceType, grant.Role)?.Contains(permission.Code) == true)
                {
                    return new Decision(true, DecisionReason.ResourceGrant, $"{grant.Role} on {target} via {grant.Via}");
                }
            }
        }

        // Platform admin sits outside tenant roles; the override is audited by the caller.
        return platformAdmin
            ? new Decision(true, DecisionReason.PlatformAdmin, "platform admin")
            : new Decision(false, DecisionReason.NoAccess);
    }

    public async Task<bool> IsAllowedAsync(string scope, string user, string operation, string? resource, CancellationToken ct)
    {
        ResourceRef? target = null;
        if (resource is not null)
        {
            if (!ResourceRef.TryParse(resource, out var parsed))
            {
                return false;
            }

            target = parsed;
        }

        return (await ExplainAsync(Subject.ForUser(scope, user), new PermissionKey(operation), target, ct)).Allowed;
    }

    public async Task<VisibleResources> VisibleIdsAsync(Subject subject, PermissionKey permission, string resourceType, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(subject);
        if (subject.Kind != SubjectKind.User)
        {
            return VisibleResources.Nothing;
        }

        var snapshot = await snapshots.GetAsync(subject.TenantId, subject.Id, ct);
        if (snapshot.Version > 0 && admins.IsPlatformAdmin(subject.Id))
        {
            return VisibleResources.Everything;
        }

        if (!snapshot.IsMember)
        {
            return VisibleResources.Nothing;
        }

        if (snapshot.Permissions.Contains(permission.Code))
        {
            return VisibleResources.Everything;
        }

        var ids = snapshot.Grants
            .Where(g => g.ResourceType == resourceType
                        && catalog.ResourceRolePermissions(g.ResourceType, g.Role)?.Contains(permission.Code) == true)
            .Select(g => g.ResourceId)
            .ToHashSet(StringComparer.Ordinal);
        return new VisibleResources(false, ids);
    }

    public async Task<AccessReport> ReportAsync(Subject subject, ResourceRef? resource, CancellationToken ct, bool explain = false)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var snapshot = await snapshots.GetAsync(subject.TenantId, subject.Id, ct);
        var platformAdmin = snapshot.Version > 0 && admins.IsPlatformAdmin(subject.Id);

        var tenantPermissions = platformAdmin && !snapshot.IsMember
            ? catalog.Permissions.Select(p => p.Code).ToHashSet(StringComparer.Ordinal)
            : snapshot.Permissions.ToHashSet(StringComparer.Ordinal);

        var sources = new List<PermissionSource>();
        if (explain)
        {
            sources.AddRange(snapshot.RolePermissions.SelectMany(role => role.Value.Order(StringComparer.Ordinal)
                .Select(code => new PermissionSource(code, "role", RoleId: role.Key))));
        }

        var resourceRoles = new SortedSet<string>(StringComparer.Ordinal);
        var resourcePermissions = new SortedSet<string>(tenantPermissions, StringComparer.Ordinal);
        if (resource is { } target)
        {
            foreach (var grant in snapshot.Grants.Where(g => g.ResourceType == target.Type && g.ResourceId == target.Id))
            {
                resourceRoles.Add(grant.Role);
                var permissions = catalog.ResourceRolePermissions(grant.ResourceType, grant.Role);
                if (permissions is null)
                {
                    continue;
                }

                resourcePermissions.UnionWith(permissions);
                if (explain)
                {
                    sources.AddRange(permissions.Order(StringComparer.Ordinal).Select(code => new PermissionSource(
                        code, "grant", GrantId: grant.Id, ResourceRole: grant.Role, Via: grant.Indirect ? grant.Via : null)));
                }
            }
        }

        if (explain && platformAdmin)
        {
            sources.AddRange(catalog.Permissions.Select(p => new PermissionSource(p.Code, "platform_admin")));
        }

        return new AccessReport(snapshot.IsMember, platformAdmin, snapshot.Version, snapshot.RoleIds,
            tenantPermissions.Order(StringComparer.Ordinal).ToList(), resourceRoles.ToList(), resourcePermissions.ToList()) { Sources = sources };
    }
}
