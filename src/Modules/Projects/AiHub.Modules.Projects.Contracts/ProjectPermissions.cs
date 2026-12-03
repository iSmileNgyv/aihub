using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tenancy.Contracts;

namespace AiHub.Modules.Projects.Contracts;

public static class ProjectPermissions
{
    public const string Module = "projects";
    public const string Resource = "project";
    public const string OwnerRole = "owner";
    public const string EditorRole = "editor";
    public const string ViewerRole = "viewer";

    public static readonly PermissionKey List = new("projects.list");
    public static readonly PermissionKey Read = new("projects.read");
    public static readonly PermissionKey Create = new("projects.create");
    public static readonly PermissionKey Update = new("projects.update");
    public static readonly PermissionKey Archive = new("projects.archive");
    public static readonly PermissionKey Runtime = new("projects.runtime");
    public static readonly PermissionKey Detect = new("projects.detect");
    public static readonly PermissionKey Sync = new("projects.sync");
    public static readonly PermissionKey SecretsRead = new("projects.secrets.read");
    public static readonly PermissionKey SecretsWrite = new("projects.secrets.write");
    public static readonly PermissionKey SecretsReveal = new("projects.secrets.reveal");
    public static readonly PermissionKey SecretsProduction = new("projects.secrets.production");
    public static readonly PermissionKey Deploy = new("projects.deploy");
    public static readonly PermissionKey Preview = new("projects.preview");
    public static readonly PermissionKey DeployApprove = new("projects.deploy.approve");
    public static readonly PermissionKey PullRequestsRead = new("projects.pull_requests.read");
    public static readonly PermissionKey PullRequestsMerge = new("projects.pull_requests.merge");
    public static readonly PermissionKey ContainersRead = new("projects.containers.read");
    public static readonly PermissionKey ContainersManage = new("projects.containers.manage");
    public static readonly PermissionKey ContainersExec = new("projects.containers.exec");

    public static ModuleAuthorizationManifest Manifest { get; } = new(
        Module,
        [
            new(List, "List projects", RoleSet.Everyone),
            new(Read, "Read projects", RoleSet.Everyone),
            new(Create, "Create projects", RoleSet.Collaborators),
            new(Update, "Update projects", RoleSet.Collaborators),
            new(Archive, "Archive projects", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(Runtime, "Change where and how a project runs on its server", RoleSet.Administrators),
            new(Detect, "Scan a project for services and confirm them", RoleSet.Collaborators),
            new(Sync, "Pull, push and resolve conflicts of a project's repository", RoleSet.Collaborators),
            new(SecretsRead, "List a project's environment variables (secret values stay masked) and export plain ones", RoleSet.Collaborators),
            new(SecretsWrite, "Add, change, delete and import development and staging variables and secrets", RoleSet.Collaborators, RequiresStepUpByDefault: true),
            new(SecretsReveal, "Reveal a secret value (every reveal is audited)", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(SecretsProduction, "Change or reveal production variables and secrets", RoleSet.Owner, RequiresStepUpByDefault: true),
            new(Deploy, "Deploy to production and roll back", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(Preview, "Deploy to preview and staging environments", RoleSet.Collaborators),
            new(DeployApprove, "Approve deploys to protected environments", RoleSet.Owner),
            new(PullRequestsRead, "Read pull requests", RoleSet.Everyone),
            new(PullRequestsMerge, "Merge, close or request changes on pull requests", RoleSet.Administrators),
            new(ContainersRead, "List a project's containers, their resource use and logs", RoleSet.Collaborators),
            new(ContainersManage, "Start, stop and restart a project's containers (audited)", RoleSet.Collaborators),
            new(ContainersExec, "Run a command inside a project's container (audited)", RoleSet.Administrators, RequiresStepUpByDefault: true),
        ],
        [
            new(Resource, ViewerRole, [Read, PullRequestsRead]),
            new(Resource, EditorRole, [Read, Update, SecretsRead, SecretsWrite, Preview, Runtime, Detect, Sync, PullRequestsRead, PullRequestsMerge, ContainersRead, ContainersManage]),
            new(Resource, OwnerRole, [Read, Update, SecretsRead, SecretsWrite, SecretsReveal, Deploy, Preview, DeployApprove, SecretsProduction, Archive, Runtime, Detect, Sync, PullRequestsRead, PullRequestsMerge, ContainersRead, ContainersManage, ContainersExec, TenancyPermissions.Grants.Read, TenancyPermissions.Grants.Manage]),
        ]);
}
