using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Deploy.Features;

internal sealed class DeployEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(DeployRoutes.Environments, async ([FromRoute(Name = DeployRoutes.Project)] string project, EnvironmentService service, CancellationToken ct) =>
                TypedResults.Ok(await service.ListAsync(project, ct)))
            .RequirePermission(ProjectPermissions.Read, DeployRoutes.ResourceAsync)
            .WithName("getProjectsEnvironments").WithTags(DeployModule.Tag);

        routes.MapGet(DeployRoutes.Environments + "/targets", async ([FromRoute(Name = DeployRoutes.Project)] string project, EnvironmentService service, CancellationToken ct) =>
                TypedResults.Ok(await service.TargetsAsync(project, ct)))
            .RequirePermission(ProjectPermissions.Deploy, DeployRoutes.ResourceAsync)
            .WithName("listEnvironmentTargets").WithTags(DeployModule.Tag);

        routes.MapPut(DeployRoutes.Environments, async ([FromRoute(Name = DeployRoutes.Project)] string project, List<EnvironmentInput> body, EnvironmentService service, CancellationToken ct) =>
                TypedResults.Ok(await service.PutAsync(project, body, ct)))
            .RequirePermission(ProjectPermissions.Deploy, DeployRoutes.ResourceAsync)
            .WithName("putProjectsEnvironments").WithTags(DeployModule.Tag);

        routes.MapGet(DeployRoutes.StagingSuggestion, async ([FromRoute(Name = DeployRoutes.Project)] string project, StagingSuggestionHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(project, ct)))
            .RequirePermission(ProjectPermissions.Read, DeployRoutes.ResourceAsync)
            .WithName("getStagingDeploySuggestion").WithTags(DeployModule.Tag);

        routes.MapPost(DeployRoutes.Precheck, async ([FromRoute(Name = DeployRoutes.Project)] string project, DeployRequestInput body, DeploymentService service, CancellationToken ct) =>
                TypedResults.Ok(await service.PrecheckAsync(project, body, ct)))
            .RequirePermission(ProjectPermissions.Preview, DeployRoutes.ResourceAsync)
            .WithName("postProjectsDeploymentsPrecheck").WithTags(DeployModule.Tag);

        routes.MapGet(DeployRoutes.Deployments, async ([FromRoute(Name = DeployRoutes.Project)] string project, string? kind, string? environment, string? cursor, int? limit,
                DeploymentService service, CancellationToken ct) => TypedResults.Ok(await service.ListAsync(project, kind, environment, cursor, limit, ct)))
            .RequirePermission(ProjectPermissions.Read, DeployRoutes.ResourceAsync)
            .WithName("getProjectsDeployments").WithTags(DeployModule.Tag);

        routes.MapPost(DeployRoutes.Deployments, async ([FromRoute(Name = DeployRoutes.Project)] string project, DeployRequestInput body, DeploymentService service, HttpContext http, CancellationToken ct) =>
                TypedResults.Accepted((string?)null, await service.CreateAsync(project, body, http, ct)))
            .RequirePermission(ProjectPermissions.Preview, DeployRoutes.ResourceAsync, deferStepUp: true)
            .WithName("postProjectsDeployments").WithTags(DeployModule.Tag);

        routes.MapGet(DeployRoutes.Item, async ([FromRoute(Name = DeployRoutes.Project)] string project, string deployment_id, DeploymentService service, CancellationToken ct) =>
                TypedResults.Ok(await service.GetAsync(project, deployment_id, ct)))
            .RequirePermission(ProjectPermissions.Read, DeployRoutes.ResourceAsync)
            .WithName("getProjectsDeploymentsById").WithTags(DeployModule.Tag);

        routes.MapGet(DeployRoutes.RollbackTargets, async ([FromRoute(Name = DeployRoutes.Project)] string project, string deployment_id, DeploymentService service, CancellationToken ct) =>
                TypedResults.Ok(await service.TargetsAsync(project, deployment_id, ct)))
            .RequirePermission(ProjectPermissions.Read, DeployRoutes.ResourceAsync)
            .WithName("getProjectsDeploymentsRollbackTargets").WithTags(DeployModule.Tag);

        routes.MapPost(DeployRoutes.Rollback, async ([FromRoute(Name = DeployRoutes.Project)] string project, string deployment_id, DeploymentService service, HttpContext http, CancellationToken ct) =>
                TypedResults.Accepted((string?)null, await service.RollbackAsync(project, deployment_id, http, ct)))
            .RequirePermission(ProjectPermissions.Deploy, DeployRoutes.ResourceAsync, deferStepUp: true)
            .WithName("postProjectsDeploymentsRollback").WithTags(DeployModule.Tag);

        routes.MapGet(DeployRoutes.Logs, (HttpContext http, [FromRoute(Name = DeployRoutes.Project)] string project, string deployment_id, DeployLogsHandler handler, CancellationToken ct, long? after) =>
                handler.StreamAsync(http, project, deployment_id, after ?? 0, ct))
            .RequirePermission(ProjectPermissions.Read, DeployRoutes.ResourceAsync)
            .WithName("getProjectsDeploymentsLogs").WithTags(DeployModule.Tag);
    }
}
