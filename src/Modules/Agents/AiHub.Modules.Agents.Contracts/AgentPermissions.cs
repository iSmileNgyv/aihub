using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tenancy.Contracts;

namespace AiHub.Modules.Agents.Contracts;

public static class AgentPermissions
{
    public const string Module = "agents";
    public const string Resource = "agent";
    public const string OwnerRole = "owner";
    public const string UserRole = "user";

    public static readonly PermissionKey List = new("agents.list");
    public static readonly PermissionKey Read = new("agents.read");
    public static readonly PermissionKey Create = new("agents.create");
    public static readonly PermissionKey Update = new("agents.update");
    public static readonly PermissionKey Archive = new("agents.archive");
    public static readonly PermissionKey Use = new("agents.use");
    public static readonly PermissionKey Permissions = new("agents.permissions");

    public static ModuleAuthorizationManifest Manifest { get; } = new(
        Module,
        [
            new(List, "List agents", RoleSet.Everyone),
            new(Read, "Read agents", RoleSet.Everyone),
            new(Create, "Create agents", RoleSet.Collaborators),
            new(Update, "Update agents", RoleSet.Administrators),
            new(Archive, "Archive agents", RoleSet.Administrators),
            new(Use, "Use agents", RoleSet.Collaborators),
            new(Permissions, "Manage agent permission rules", RoleSet.Administrators, RequiresStepUpByDefault: true),
        ],
        [
            new(Resource, UserRole, [Read, Use]),
            new(Resource, OwnerRole, [Read, Use, Update, Archive, TenancyPermissions.Grants.Read, TenancyPermissions.Grants.Manage]),
        ]);
}
