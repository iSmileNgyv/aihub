using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tenancy.Contracts;

namespace AiHub.Modules.Models.Contracts;

public static class ModelPermissions
{
    public const string Module = "models";
    public const string AccountResource = "model_account";
    public const string UserRole = "user";
    public const string OwnerRole = "owner";

    public static readonly PermissionKey ManagePool = new("models.pool.manage");
    public static readonly PermissionKey List = new("models.accounts.list");
    public static readonly PermissionKey Read = new("models.accounts.read");
    public static readonly PermissionKey Create = new("models.accounts.create");
    public static readonly PermissionKey Use = new("models.accounts.use");

    public static ModuleAuthorizationManifest Manifest { get; } = new(
        Module,
        [
            new(List, "List model accounts", RoleSet.Everyone),
            new(Read, "Read model account metadata", RoleSet.Everyone),
            new(Create, "Connect or remove your own model account", RoleSet.Collaborators),
            new(Use, "Use a model account", RoleSet.Collaborators),
            new(ManagePool, "Change platform agent account pool and quotas", RoleSet.None,
                RequiresStepUpByDefault: true, PlatformScoped: true),
        ],
        [
            new(AccountResource, UserRole, [Read, Use]),
            new(AccountResource, OwnerRole, [Read, Use, TenancyPermissions.Grants.Read, TenancyPermissions.Grants.Manage]),
        ]);
}
