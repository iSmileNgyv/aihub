using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Features.Members;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace AiHub.Modules.Tenancy.Features.Invitations;

internal sealed record InvitationResponse(string Id, string Email, IReadOnlyList<string> Roles,
    string? InvitedBy, string Status, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt)
{
    public static InvitationResponse From(Member member, IReadOnlyList<string> roles) =>
        new(member.InvitationId!, member.Email!, roles, member.InvitedBy, "pending", member.CreatedAt, member.ExpiresAt!.Value);
}

internal sealed class InvitationEndpoints : IEndpoint
{
    private const string Collection = "/invitations";
    private const string Item = Collection + "/{invitation_id}";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Collection, async (string? cursor, int? limit, InvitationCommands commands, CancellationToken ct) =>
                TypedResults.Ok(await commands.ListAsync(cursor, limit, ct)))
            .RequirePermission(TenancyPermissions.Members.Invite).WithName("getInvitations");

        routes.MapPut(Item, async ([FromRoute(Name = "invitation_id")] string id, SetMemberRolesRequest request,
                InvitationCommands commands, CancellationToken ct) => TypedResults.Ok(await commands.UpdateAsync(id, request, ct)))
            .RequirePermission(TenancyPermissions.Members.Roles)
            .WithValidation<SetMemberRolesRequest>().WithName("putInvitations");

        routes.MapDelete(Item, async ([FromRoute(Name = "invitation_id")] string id, InvitationCommands commands, CancellationToken ct) =>
            {
                await commands.RevokeAsync(id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(TenancyPermissions.Members.Remove).WithName("deleteInvitations");

        routes.MapPost(Item + "/resend", async ([FromRoute(Name = "invitation_id")] string id, InvitationCommands commands,
                CancellationToken ct) =>
            {
                await commands.ResendAsync(id, ct);
                return TypedResults.Accepted((string?)null);
            })
            .RequirePermission(TenancyPermissions.Members.Invite).WithName("postInvitationsResend");
    }
}

internal sealed class InvitationCommands(TenancyDbContext db, ICurrentTenant tenant, ICurrentUser user,
    TenantMutation mutation, IAuthorizer authorizer, RoleStore store, IMessageBus bus, TimeProvider clock)
{
    private IQueryable<Member> Pending(string tenantId)
    {
        var now = clock.GetUtcNow();
        return db.Members.Where(m => m.TenantId == tenantId && m.Status == MemberStatus.Invited && m.ExpiresAt > now);
    }

    private async Task<Member> FindAsync(string tenantId, string id, CancellationToken ct) =>
        await Pending(tenantId).SingleOrDefaultAsync(m => m.InvitationId == id, ct)
        ?? throw Problems.NotFound("Pending invitation not found");

    public async Task<CursorPage<InvitationResponse>> ListAsync(string? cursor, int? limit, CancellationToken ct)
    {
        var page = PageRequest.Create(cursor, limit);
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var rows = await Pending(tenantId).AsNoTracking()
            .Where(m => string.Compare(m.InvitationId, page.After ?? string.Empty) > 0)
            .OrderBy(m => m.InvitationId).Take(page.FetchSize).ToListAsync(ct);
        var members = await MemberMapper.ToResponsesAsync(db, rows, ct);
        var responses = rows.Select((row, index) => InvitationResponse.From(row, members[index].Roles)).ToList();
        return CursorPage.From(responses, page.Limit, row => row.Id);
    }

    public async Task<InvitationResponse> UpdateAsync(string id, SetMemberRolesRequest request, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        return await mutation.RunAsync(tenantId, async () =>
        {
            var invite = await FindAsync(tenantId, id, ct);
            var current = await db.MemberRoles.Where(r => r.MemberId == invite.Id).ToListAsync(ct);
            var oldRoles = current.Select(r => r.RoleId).ToList();
            var roles = request.Roles!.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            var changed = roles.Except(oldRoles).Concat(oldRoles.Except(roles));
            var permissions = await store.ResolveAsync(tenantId, changed, "roles", ct);
            await RoleStore.EnsureCallerHoldsAsync(authorizer, Subject.ForUser(tenantId, user.UserId),
                permissions.Values.SelectMany(p => p), ct);
            db.MemberRoles.RemoveRange(current.Where(r => !roles.Contains(r.RoleId)));
            db.MemberRoles.AddRange(roles.Except(oldRoles)
                .Select(role => new MemberRole { MemberId = invite.Id, TenantId = tenantId, RoleId = role }));
            return InvitationResponse.From(invite, roles);
        }, ct);
    }

    public async Task RevokeAsync(string id, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        await mutation.RunAsync(tenantId, async () =>
        {
            var invite = await FindAsync(tenantId, id, ct);
            await db.MemberRoles.Where(r => r.MemberId == invite.Id).ExecuteDeleteAsync(ct);
            invite.Status = MemberStatus.Revoked;
            return 0;
        }, ct);
    }

    public async Task ResendAsync(string id, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        await FindAsync(tenantId, id, ct);
        await bus.PublishAsync(new InvitationResendRequested(tenantId, id, clock.GetUtcNow()));
    }
}
