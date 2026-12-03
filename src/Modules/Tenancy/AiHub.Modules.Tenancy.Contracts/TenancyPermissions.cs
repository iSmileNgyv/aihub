using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Tenancy.Contracts;

/// <summary>The permissions of the tenancy module. Use these constants; never write permission strings by hand.</summary>
public static class TenancyPermissions
{
    public const string Module = "tenancy";

    public static readonly PermissionKey StepUpPolicy = new("tenancy.access.step_up");

    public const string MembersModule = "members";

    public static class Members
    {
        public static readonly PermissionKey Read = new("tenancy.members.read");
        public static readonly PermissionKey Invite = new("members.invite");
        public static readonly PermissionKey Remove = new("members.remove");
        public static readonly PermissionKey Roles = new("members.roles");
        internal const string LegacyInvite = "tenancy.members.invite";

        public static readonly PermissionKey ManageRoles = new("tenancy.members.manage_roles");

        public static IEnumerable<string> Expand(string code) => code switch
        {
            LegacyInvite => [LegacyInvite, Invite.Code],
            _ when code == ManageRoles.Code => [ManageRoles.Code, Roles.Code],
            _ => [code],
        };
    }

    public static class Roles
    {
        public static readonly PermissionKey Read = new("tenancy.roles.read");
        public static readonly PermissionKey Manage = new("tenancy.roles.manage");
    }

    public static class Grants
    {
        public static readonly PermissionKey Read = new("tenancy.grants.read");
        public static readonly PermissionKey Manage = new("tenancy.grants.manage");
    }

    public static class Tenant
    {
        public static readonly PermissionKey Delete = new("tenancy.tenant.delete");
        public static readonly PermissionKey ManageBilling = new("tenancy.billing.manage");
    }

    public static ModuleAuthorizationManifest MembersManifest { get; } = new(MembersModule,
        [
            new(Members.Invite, "Invite members", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(Members.Remove, "Remove members and revoke invitations", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(Members.Roles, "Set member and invitation roles", RoleSet.Administrators, RequiresStepUpByDefault: true),
        ], []);

    /// <summary>What the module adds to the catalog (collected at startup).</summary>
    public static ModuleAuthorizationManifest Manifest { get; } = new(
        Module,
        [
            new(Members.Read, "List tenant members", RoleSet.Everyone),
            new(new(Members.LegacyInvite), "Invite members to the tenant", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(Members.ManageRoles, "Change the tenant roles of a member", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(StepUpPolicy, "Change the step-up policy", RoleSet.Administrators, AlwaysRequiresStepUp: true),
            new(Roles.Read, "List tenant roles and the permission catalog", RoleSet.Everyone),
            new(Roles.Manage, "Create, change and delete custom tenant roles", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(Grants.Read, "List who has access to a resource", RoleSet.Collaborators),
            new(Grants.Manage, "Give or revoke access to a resource", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(Tenant.Delete, "Delete the tenant", RoleSet.Owner, RequiresStepUpByDefault: true),
            new(Tenant.ManageBilling, "Manage billing and the plan", RoleSet.Owner),
        ],
        []);
}
