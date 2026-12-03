using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Features.Members;

internal sealed record InviteMemberRequest(string? Email, string[]? Roles);

internal sealed record SetMemberRolesRequest(string[]? Roles);

internal sealed class InviteMemberValidator : AbstractValidator<InviteMemberRequest>
{
    public InviteMemberValidator()
    {
        RuleFor(x => x.Email).NotEmpty().EmailAddress().MaximumLength(TenancyConstants.EmailMaxLength);
        RuleFor(x => x.Roles).NotEmpty();
        RuleForEach(x => x.Roles).NotEmpty();
    }
}

internal sealed class SetMemberRolesValidator : AbstractValidator<SetMemberRolesRequest>
{
    public SetMemberRolesValidator()
    {
        RuleFor(x => x.Roles).NotEmpty();
        RuleForEach(x => x.Roles).NotEmpty();
    }
}

/// <summary>GET/POST /members and PUT /members/{user_id}/roles.</summary>
internal sealed class MemberEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/members", async (string? cursor, int? limit, ICurrentTenant tenant, TenancyDbContext db, TimeProvider clock, CancellationToken ct) =>
            {
                var page = PageRequest.Create(cursor, limit);
                var tenantId = (await tenant.GetAsync(ct)).TenantId;
                var after = page.After ?? string.Empty;
                var now = clock.GetUtcNow();
                var rows = await db.Members.AsNoTracking()
                    .Where(m => m.TenantId == tenantId && string.Compare(m.Id, after) > 0
                        && (m.Status == MemberStatus.Active || (m.Status == MemberStatus.Invited && m.ExpiresAt > now)))
                    .OrderBy(m => m.Id).Take(page.FetchSize).ToListAsync(ct);
                var responses = await MemberMapper.ToResponsesAsync(db, rows, ct);
                // Cursor key = member id, so map responses back to their rows by position.
                var ids = rows.Select(r => r.Id).ToList();
                var paged = CursorPage.From(Enumerable.Range(0, responses.Count).ToList(), page.Limit, i => ids[i]);
                return TypedResults.Ok(new CursorPage<MemberResponse>(paged.Items.Select(i => responses[i]).ToList(), paged.NextCursor));
            })
            .RequirePermission(TenancyPermissions.Members.Read)
            .WithName("getMembers").WithTags(TenancyConstants.Tag).WithSummary("Tenant members");

        routes.MapPost("/members", async (InviteMemberRequest request, MemberCommands commands, CancellationToken ct) =>
                HttpResults.Created(await commands.InviteAsync(request, ct)))
            .RequirePermission(TenancyPermissions.Members.Invite)
            .WithValidation<InviteMemberRequest>()
            .WithName("postMembers").WithTags(TenancyConstants.Tag).WithSummary("Invite a member by e-mail");

        routes.MapPut("/members/{userId}/roles", async (string userId, SetMemberRolesRequest request, MemberCommands commands, CancellationToken ct) =>
                TypedResults.Ok(await commands.SetRolesAsync(userId, request, ct)))
            .RequirePermission(TenancyPermissions.Members.Roles)
            .WithValidation<SetMemberRolesRequest>()
            .WithName("putMembersRoles").WithTags(TenancyConstants.Tag).WithSummary("Set the tenant roles of a member");
        routes.MapDelete("/members/{user_id}", async (string user_id, MemberCommands commands, CancellationToken ct) =>
            {
                await commands.RemoveAsync(user_id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(TenancyPermissions.Members.Remove)
            .WithName("deleteMembers").WithTags(TenancyConstants.Tag);
    }
}

internal sealed class MemberCommands(
    ICurrentTenant tenant, ICurrentUser user, IAuthorizer authorizer, TenancyDbContext db, TenantMutation mutation,
    RoleStore store, IPrefixedIdGenerator ids, TimeProvider clock)
{
    private const string RolesField = "roles";

    public async Task<MemberResponse> InviteAsync(InviteMemberRequest request, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var email = request.Email!.Trim();
        var roleIds = request.Roles!.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var permissions = await store.ResolveAsync(tenantId, roleIds, RolesField, ct);
        await RoleStore.EnsureCallerHoldsAsync(authorizer, Subject.ForUser(tenantId, user.UserId), permissions.Values.SelectMany(p => p), ct);

        return await mutation.RunAsync(tenantId, async () =>
        {
#pragma warning disable CA1862 // translated to SQL lower()
            var lower = email.ToLowerInvariant();
            if (await db.Members.AnyAsync(m => m.TenantId == tenantId && m.Email != null && m.Email.ToLower() == lower
                    && (m.Status == MemberStatus.Active || (m.Status == MemberStatus.Invited && m.ExpiresAt > clock.GetUtcNow())), ct))
#pragma warning restore CA1862
            {
                throw Problems.Conflict(TenancyProblems.MemberExists, "Member already exists");
            }

            var now = clock.GetUtcNow();
            var member = new Member
            {
                Id = ids.Create(TenancyConstants.IdPrefixes.Member),
                TenantId = tenantId,
                Email = email,
                Status = MemberStatus.Invited,
                CreatedAt = now,
                InvitationId = ids.Create(TenancyConstants.IdPrefixes.Invitation),
                InvitedBy = user.UserId,
                ExpiresAt = now + TenancyConstants.InvitationLifetime,
            };
            db.Members.Add(member);
            db.MemberRoles.AddRange(roleIds.Select(r => new MemberRole { MemberId = member.Id, TenantId = tenantId, RoleId = r }));
            return new MemberResponse(null, member.Email, null, roleIds, member.Status, member.InvitationId);
        }, ct);
    }

    public async Task<MemberResponse> SetRolesAsync(string userId, SetMemberRolesRequest request, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var newRoles = request.Roles!.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var newPermissions = await store.ResolveAsync(tenantId, newRoles, RolesField, ct);

        return await mutation.RunAsync(tenantId, async () =>
        {
            var member = await db.Members.FirstOrDefaultAsync(m => m.TenantId == tenantId && m.UserId == userId, ct)
                ?? throw Problems.NotFound("Member not found");
            var current = await db.MemberRoles.Where(r => r.MemberId == member.Id).ToListAsync(ct);
            var oldRoles = current.Select(r => r.RoleId).ToList();

            // Adding or removing a role needs every permission of that role: an admin cannot make anyone an owner.
            var changed = newRoles.Except(oldRoles).Union(oldRoles.Except(newRoles)).ToList();
            var changedPermissions = await store.ResolveAsync(tenantId, changed, RolesField, ct);
            await RoleStore.EnsureCallerHoldsAsync(authorizer, Subject.ForUser(tenantId, user.UserId),
                changedPermissions.Values.SelectMany(p => p), ct);

            if (oldRoles.Contains(BuiltInRoles.Owner) && !newRoles.Contains(BuiltInRoles.Owner)
                && member.Status == MemberStatus.Active)
            {
                await EnsureAnotherOwnerAsync(tenantId, member.Id, ct);
            }

            db.MemberRoles.RemoveRange(current.Where(r => !newRoles.Contains(r.RoleId)));
            db.MemberRoles.AddRange(newRoles.Except(oldRoles)
                .Select(r => new MemberRole { MemberId = member.Id, TenantId = tenantId, RoleId = r }));
            return new MemberResponse(member.UserId, member.Email, member.Name, newRoles, member.Status);
        }, ct);
    }

    public async Task RemoveAsync(string userId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        await mutation.RunAsync(tenantId, async () =>
        {
            var member = await db.Members.SingleOrDefaultAsync(m => m.TenantId == tenantId
                && m.UserId == userId && m.Status == MemberStatus.Active, ct)
                ?? throw Problems.NotFound("Member not found");
            var roles = await db.MemberRoles.Where(r => r.MemberId == member.Id).ToListAsync(ct);
            if (roles.Any(r => r.RoleId == BuiltInRoles.Owner))
            {
                await EnsureAnotherOwnerAsync(tenantId, member.Id, ct);
                if (userId == user.UserId)
                {
                    throw Problems.Conflict(TenancyProblems.LastOwner, "Owners cannot remove their own membership");
                }
            }

            var permissions = await store.ResolveAsync(tenantId, roles.Select(r => r.RoleId), RolesField, ct);
            await RoleStore.EnsureCallerHoldsAsync(authorizer, Subject.ForUser(tenantId, user.UserId),
                permissions.Values.SelectMany(p => p), ct);
            await db.Grants.Where(g => g.TenantId == tenantId && g.SubjectType == SubjectKinds.User
                && g.SubjectId == userId).ExecuteDeleteAsync(ct);
            db.MemberRoles.RemoveRange(roles);
            db.Members.Remove(member);
            return 0;
        }, ct);
    }

    /// <summary>Last owner protection: the tenant must keep at least one other active owner.</summary>
    private async Task EnsureAnotherOwnerAsync(string tenantId, string memberId, CancellationToken ct)
    {
        var others = await (from role in db.MemberRoles
                            join member in db.Members on role.MemberId equals member.Id
                            where role.TenantId == tenantId && role.RoleId == BuiltInRoles.Owner
                                  && member.Id != memberId && member.Status == MemberStatus.Active
                            select role.MemberId).AnyAsync(ct);
        if (!others)
        {
            throw Problems.Conflict(TenancyProblems.LastOwner, "A tenant needs at least one owner",
                "Make another member an owner first.");
        }
    }
}
