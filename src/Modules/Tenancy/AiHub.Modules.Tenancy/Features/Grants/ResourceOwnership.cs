using System.Data.Common;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Features.Grants;

internal sealed class ResourceOwnership(
    ICurrentTenant tenant, ICurrentUser user, TenancyDbContext db, TenantMutation mutation,
    PermissionCatalog catalog, IPrefixedIdGenerator ids, TimeProvider clock) : IResourceOwnership, IResourceOwnerGrants
{
    public async Task CreateAsync(ResourceRef resource, string ownerRole,
        Func<DbTransaction, CancellationToken, Task> persistResource, CancellationToken ct)
    {
        ValidateRole(resource, ownerRole);
        var owner = Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);
        await mutation.RunAsync(owner.TenantId, async transaction =>
        {
            AddGrant(owner, resource, ownerRole);
            await persistResource(transaction, ct);
            return 0;
        }, ct);
    }

    public async Task EnsureAsync(Subject owner, ResourceRef resource, string role, CancellationToken ct)
    {
        ValidateRole(resource, role);
        await mutation.RunAsync(owner.TenantId, async () =>
        {
            var active = await db.Members.AnyAsync(m => m.TenantId == owner.TenantId && m.UserId == owner.Id
                && m.Status == MemberStatus.Active, ct);
            if (active && !await db.Grants.AnyAsync(g => g.TenantId == owner.TenantId && g.SubjectType == SubjectKinds.User
                && g.SubjectId == owner.Id && g.ResourceType == resource.Type && g.ResourceId == resource.Id && g.Role == role, ct))
            {
                AddGrant(owner, resource, role);
            }
            return 0;
        }, ct);
    }

    private void ValidateRole(ResourceRef resource, string role)
    {
        if (catalog.ResourceRolePermissions(resource.Type, role) is null)
            throw new InvalidOperationException("The resource owner role must be registered.");
    }

    private void AddGrant(Subject owner, ResourceRef resource, string role) => db.Grants.Add(new Grant
    {
        Id = ids.Create(TenancyConstants.IdPrefixes.Grant),
        TenantId = owner.TenantId,
        SubjectType = SubjectKinds.User,
        SubjectId = owner.Id,
        ResourceType = resource.Type,
        ResourceId = resource.Id,
        Role = role,
        GrantedBy = owner.Id,
        CreatedAt = clock.GetUtcNow(),
    });
}

internal sealed class ResourceOwners(TenancyDbContext db) : IResourceOwners
{
    public async Task<IReadOnlyList<string>> UserIdsAsync(string tenantId, ResourceRef resource, string role, CancellationToken ct) =>
        await db.Grants.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.ResourceType == resource.Type && x.ResourceId == resource.Id && x.Role == role
                        && x.SubjectType == SubjectKinds.User)
            .OrderBy(x => x.CreatedAt).Select(x => x.SubjectId).ToListAsync(ct);
}
