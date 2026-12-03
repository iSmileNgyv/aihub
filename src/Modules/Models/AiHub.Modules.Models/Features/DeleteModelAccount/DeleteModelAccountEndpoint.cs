using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Models.Features.DeleteModelAccount;

internal sealed class DeleteModelAccountEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapDelete(ModelAccountRoutes.Item, async (string account_id, DeleteModelAccountHandler handler, CancellationToken ct) =>
            {
                await handler.DeleteAsync(account_id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(ModelPermissions.Create)
            .WithoutIdempotency()
            .WithName("deleteModelAccounts").WithTags(ModelsModule.Tag);
}

/// <summary>Removes the caller's own account (the credential row goes with it).</summary>
internal sealed class DeleteModelAccountHandler(ModelsDbContext db, ICurrentTenant tenant, ICurrentUser user)
{
    public async Task DeleteAsync(string accountId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId && x.TenantId == tenantId, ct)
            ?? throw Problems.NotFound("Account not found");
        if (account.OwnerUserId != user.UserId)
        {
            throw Problems.Forbidden("Forbidden", "Only the owner can remove this account.");
        }

        db.Accounts.Remove(account);
        await db.SaveChangesAsync(ct);
    }
}
