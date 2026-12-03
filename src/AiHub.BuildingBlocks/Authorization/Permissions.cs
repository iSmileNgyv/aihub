using Iso.Access;

namespace AiHub.BuildingBlocks.Authorization;

/// <summary>A permission code, e.g. <c>tenancy.members.invite</c>. Declared by modules in their <c>.Contracts</c>.</summary>
public readonly record struct PermissionKey(string Code)
{
    public override string ToString() => Code;
}

/// <summary>Ids of the built-in (immutable) tenant roles.</summary>
public static class BuiltInRoles
{
    public const string Owner = "owner";
    public const string Admin = "admin";
    public const string Member = "member";
    public const string Viewer = "viewer";

    public static IReadOnlyList<string> All { get; } = [Owner, Admin, Member, Viewer];

    public static bool IsBuiltIn(string roleId) => All.Contains(roleId, StringComparer.Ordinal);

    public static string Description(string roleId) => roleId switch
    {
        Owner => "Everything, including billing, deleting the tenant and transferring ownership",
        Admin => "Everything except billing and deleting the tenant",
        Member => "Works with agents and creates projects; other people's projects only through grants",
        Viewer => "Read only",
        _ => string.Empty,
    };
}

/// <summary>Built-in roles a permission is given to by default. Owner always receives every permission.</summary>
[Flags]
public enum RoleSet
{
    None = 0,
    Owner = 1,
    Admin = 2,
    Member = 4,
    Viewer = 8,
    Administrators = Owner | Admin,
    Collaborators = Owner | Admin | Member,
    Everyone = Owner | Admin | Member | Viewer,
}

/// <summary>A permission as declared by a module.</summary>
public sealed record PermissionDefinition(PermissionKey Permission, string Description, RoleSet DefaultRoles,
    bool RequiresStepUpByDefault = false, bool AlwaysRequiresStepUp = false, bool PlatformScoped = false);

/// <summary>A resource role (e.g. project editor): a set of permissions valid on one resource type.</summary>
public sealed record ResourceRoleDefinition(string ResourceType, string Role, IReadOnlyList<PermissionKey> Permissions);

/// <summary>Everything a module contributes to the authorization catalog.</summary>
public sealed record ModuleAuthorizationManifest(
    string Module,
    IReadOnlyList<PermissionDefinition> Permissions,
    IReadOnlyList<ResourceRoleDefinition> ResourceRoles);

/// <summary>A catalog entry as served by <c>GET /permissions</c>.</summary>
public sealed record CatalogEntry(string Code, string Module, string Description);

/// <summary>The merged, validated permission catalog of all modules (built once at first use).</summary>
public sealed class PermissionCatalog : IOperationCatalog
{
    private readonly Dictionary<string, CatalogEntry> permissions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> builtInRoles = new(StringComparer.Ordinal);
    private readonly Dictionary<(string Type, string Role), HashSet<string>> resourceRoles = [];

    public PermissionCatalog(IEnumerable<ModuleAuthorizationManifest> manifests)
    {
        ArgumentNullException.ThrowIfNull(manifests);
        foreach (var role in BuiltInRoles.All)
        {
            builtInRoles[role] = new HashSet<string>(StringComparer.Ordinal);
        }

        var operations = new List<Operation>();
        var manifestList = manifests.ToList();
        foreach (var manifest in manifestList)
        {
            foreach (var definition in manifest.Permissions)
            {
                var code = definition.Permission.Code;
                if (!code.StartsWith(manifest.Module + ".", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"Permission '{code}' must start with '{manifest.Module}.'.");
                }

                if (!permissions.TryAdd(code, new CatalogEntry(code, manifest.Module, definition.Description)))
                {
                    throw new InvalidOperationException($"Permission '{code}' is declared twice.");
                }

                operations.Add(new Operation(code, manifest.Module, definition.Description,
                    definition.RequiresStepUpByDefault, definition.AlwaysRequiresStepUp, definition.PlatformScoped));
                if (definition.PlatformScoped)
                {
                    continue;
                }

                builtInRoles[BuiltInRoles.Owner].Add(code);
                Add(definition, RoleSet.Admin, BuiltInRoles.Admin);
                Add(definition, RoleSet.Member, BuiltInRoles.Member);
                Add(definition, RoleSet.Viewer, BuiltInRoles.Viewer);
            }
        }

        foreach (var definition in manifestList.SelectMany(m => m.ResourceRoles))
        {
            var unknown = definition.Permissions.Where(p => !permissions.ContainsKey(p.Code)).ToList();
            if (unknown.Count > 0)
            {
                throw new InvalidOperationException(
                    $"Resource role {definition.ResourceType}:{definition.Role} references unknown permissions: {string.Join(", ", unknown)}.");
            }

            if (!resourceRoles.TryAdd((definition.ResourceType, definition.Role),
                    definition.Permissions.Select(p => p.Code).ToHashSet(StringComparer.Ordinal)))
            {
                throw new InvalidOperationException($"Resource role {definition.ResourceType}:{definition.Role} is declared twice.");
            }
        }

        Operations = operations.OrderBy(p => p.Code, StringComparer.Ordinal).ToList();
        Permissions = permissions.Values.Where(entry => IsKnown(entry.Code)).OrderBy(p => p.Code, StringComparer.Ordinal).ToList();
        ResourceRoles = resourceRoles
            .OrderBy(r => r.Key.Type, StringComparer.Ordinal).ThenBy(r => r.Key.Role, StringComparer.Ordinal)
            .Select(r => new ResourceRoleDefinition(r.Key.Type, r.Key.Role,
                r.Value.Order(StringComparer.Ordinal).Select(c => new PermissionKey(c)).ToList()))
            .ToList();
    }

    public IReadOnlyList<Operation> Operations { get; }

    public IReadOnlyList<CatalogEntry> Permissions { get; }

    public IReadOnlyList<ResourceRoleDefinition> ResourceRoles { get; }

    public bool IsKnown(string code) => permissions.ContainsKey(code)
        && !Operations.Any(operation => operation.Code == code && operation.PlatformScoped);

    /// <summary>Permissions of a built-in role, or null when <paramref name="roleId"/> is not built-in.</summary>
    public IReadOnlySet<string>? BuiltInRolePermissions(string roleId) =>
        builtInRoles.TryGetValue(roleId, out var set) ? set : null;

    public bool IsResourceType(string type) => resourceRoles.Keys.Any(k => k.Type == type);

    /// <summary>Permissions of a resource role, or null when the role is not declared for the type.</summary>
    public IReadOnlySet<string>? ResourceRolePermissions(string type, string role) =>
        resourceRoles.TryGetValue((type, role), out var set) ? set : null;

    private void Add(PermissionDefinition definition, RoleSet flag, string roleId)
    {
        if (definition.DefaultRoles.HasFlag(flag))
        {
            builtInRoles[roleId].Add(definition.Permission.Code);
        }
    }
}
