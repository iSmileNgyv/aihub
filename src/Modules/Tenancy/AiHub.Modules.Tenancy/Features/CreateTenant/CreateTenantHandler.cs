using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Persistence;
using Wolverine.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Features.CreateTenant;

/// <summary>
/// Writes the tenant, the owner membership and the <see cref="TenantCreated"/> event in one transaction
/// (Wolverine transactional outbox). Named <c>Execute</c> on purpose so Wolverine does not treat it as a message handler.
/// </summary>
internal sealed class CreateTenantHandler(
    IDbContextOutbox<TenancyDbContext> outbox,
    ICurrentUser user,
    IPrefixedIdGenerator ids,
    TimeProvider clock)
{
    public async Task<TenantResponse> ExecuteAsync(CreateTenantRequest request, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var tenant = new Tenant
        {
            Id = ids.Create(TenancyConstants.IdPrefixes.Tenant),
            Name = request.Name!.Trim(),
            Plan = TenancyConstants.DefaultPlan,
            CreatedAt = now,
        };
        var owner = new Member
        {
            Id = ids.Create(TenancyConstants.IdPrefixes.Member),
            TenantId = tenant.Id,
            UserId = user.UserId,
            Email = user.Email,
            Name = user.Name,
            Status = MemberStatus.Active,
            CreatedAt = now,
        };

        outbox.DbContext.Tenants.Add(tenant);
        outbox.DbContext.Members.Add(owner);
        outbox.DbContext.MemberRoles.Add(new MemberRole { MemberId = owner.Id, TenantId = tenant.Id, RoleId = BuiltInRoles.Owner });
        await outbox.PublishAsync(new TenantCreated(tenant.Id, tenant.Name, owner.UserId, now));
        await outbox.SaveChangesAndFlushMessagesAsync(cancellationToken);

        return new TenantResponse(tenant.Id, tenant.Name, tenant.Plan, tenant.CreatedAt);
    }
}
