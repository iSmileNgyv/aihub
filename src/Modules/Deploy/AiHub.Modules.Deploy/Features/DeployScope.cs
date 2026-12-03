using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Deploy.Features;

internal static class DeployRoutes
{
    public const string Project = "project_id";
    public const string Environments = "/projects/{" + Project + "}/environments";
    public const string Deployments = "/projects/{" + Project + "}/deployments";
    public const string StagingSuggestion = Deployments + "/staging-suggestion";
    public const string Precheck = Deployments + "/precheck";
    public const string Item = Deployments + "/{deployment_id}";
    public const string Rollback = Item + "/rollback";
    public const string RollbackTargets = Item + "/rollback-targets";
    public const string Logs = Item + "/logs";

    public static ValueTask<ResourceRef?> ResourceAsync(EndpointFilterInvocationContext context) =>
        ValueTask.FromResult<ResourceRef?>(new ResourceRef(ProjectPermissions.Resource, (string)context.HttpContext.GetRouteValue(Project)!));
}

/// <summary>Who is calling, the project they deploy and what they are allowed to do with it.</summary>
internal sealed class DeployScope(ICurrentTenant tenant, ICurrentUser user, IAuthorizer authorizer, IProjectDeployInfo projects)
{
    public async Task<Subject> CallerAsync(CancellationToken ct) => Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);

    public async Task<ProjectDeployInfo> ProjectAsync(Subject caller, string projectId, CancellationToken ct) =>
        await projects.GetAsync(caller.TenantId, projectId, ct) ?? throw Problems.NotFound("Project not found");

    public Task<bool> CanAsync(Subject caller, PermissionKey permission, string projectId, CancellationToken ct) =>
        authorizer.CanAsync(caller, permission, new ResourceRef(ProjectPermissions.Resource, projectId), ct);
}
