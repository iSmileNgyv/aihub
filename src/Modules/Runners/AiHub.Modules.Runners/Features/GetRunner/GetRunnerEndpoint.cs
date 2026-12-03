using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Runners.Features.GetRunner;

internal sealed class GetRunnerEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(RunnerRoutes.Item, async (string runner_id, GetRunnerHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(runner_id, ct)))
            .RequirePermission(RunnerPermissions.Read)
            .WithName("getRunner").WithTags(RunnersModule.Tag);
}

internal sealed class GetRunnerHandler(RunnerAccess access, ICurrentTenant tenant, ICurrentUser user, RunnerConnections connections)
{
    public async Task<RunnerView> GetAsync(string runnerId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var row = await access.GetAsync(tenantId, runnerId, ct, user.IsPlatformAdmin);
        return RunnerView.ForCaller(row, connections.IsOnline(row.Id), user.IsPlatformAdmin);
    }
}
