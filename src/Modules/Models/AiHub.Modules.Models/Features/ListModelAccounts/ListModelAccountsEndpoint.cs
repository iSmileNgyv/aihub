using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Models.Features.ListModelAccounts;

internal sealed class ListModelAccountsEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(ModelAccountRoutes.Collection, async (ListModelAccountsHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ListAsync(ct)))
            .RequirePermission(ModelPermissions.List)
            .WithName("getModelAccounts").WithTags(ModelsModule.Tag);
}

internal sealed class ListModelAccountsHandler(
    ModelsDbContext db, ICurrentTenant tenant, ICurrentUser user, IAuthorizer authorizer, TimeProvider clock)
{
    public async Task<ModelAccountResponse[]> ListAsync(CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var visible = await authorizer.VisibleIdsAsync(Subject.ForUser(tenantId, user.UserId),
            ModelPermissions.Read, ModelPermissions.AccountResource, ct);

        var accounts = db.Accounts.Where(x => x.TenantId == tenantId);
        if (!visible.All)
        {
            var ids = visible.Ids.ToArray();
            accounts = accounts.Where(x => ids.Contains(x.Id) || x.OwnerUserId == user.UserId);
        }

        var own = await accounts.OrderBy(x => x.Id).ToListAsync(ct);
        return [.. own.Select(x => ModelAccountResponse.From(x, user.UserId, clock))];
    }
}
