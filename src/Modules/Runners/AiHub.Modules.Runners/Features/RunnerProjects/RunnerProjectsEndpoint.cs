using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Projects.Contracts;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Runners.Features.RunnerProjects;

internal sealed class RunnerProjectsEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(RunnerRoutes.Projects, async (string runner_id, RunnerProjectsHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(runner_id, ct)))
            .RequirePermission(RunnerPermissions.Read)
            .WithName("getRunnersProjects").WithTags(RunnersModule.Tag);
}

internal sealed record RunnerProjectView(string ProjectId, string Name);

internal sealed record ServerProjectsResponse(
    string RunnerId, long MemTotalBytes, long MemUsedBytes, long MemSystemBytes, IReadOnlyList<RunnerProjectView> Projects);

internal sealed class RunnerProjectsHandler(RunnerAccess access, IProjectDirectory projects, ICurrentTenant tenant, ICurrentUser user)
{
    public async Task<ServerProjectsResponse> GetAsync(string runnerId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var runner = await access.GetAsync(tenantId, runnerId, ct, user.IsPlatformAdmin);
        var restricted = runner.IsPlatformStation() && !user.IsPlatformAdmin;
        var bound = await projects.ListByRunnerAsync(tenantId, runnerId, ct);
        return new ServerProjectsResponse(runnerId, restricted ? 0 : runner.MemTotalBytes ?? 0,
            restricted ? 0 : runner.MemUsedBytes ?? 0, 0, bound.Select(project => new RunnerProjectView(project.Id, project.Name)).ToArray());
    }
}
