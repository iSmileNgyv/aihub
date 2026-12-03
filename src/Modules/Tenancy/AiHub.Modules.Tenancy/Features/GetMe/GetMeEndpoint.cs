using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Features.GetMe;

/// <summary>OpenAPI <c>Me</c>.</summary>
internal sealed record MeResponse(
    string UserId, string? Email, string? Name, string Locale, IReadOnlyList<MeTenantResponse> Tenants);

/// <summary>GET /me: the caller (from token claims) and the tenants they belong to, with their role ids.</summary>
internal sealed class GetMeEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet("/me", async (GetMeHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ExecuteAsync(ct)))
            .RequireAuthenticatedOnly()
            .WithName("getMe")
            .WithTags(TenancyConstants.Tag)
            .WithSummary("Current user and their tenants");
}

internal sealed class GetMeHandler(ICurrentUser user, TenancyDbContext db, TenantMutationForInvites invites)
{
    public async Task<MeResponse> ExecuteAsync(CancellationToken cancellationToken)
    {
        var userId = user.UserId;
        await invites.AcceptPendingAsync(user, cancellationToken);

        var rows = await db.Members
            .AsNoTracking()
            .Where(m => m.UserId == userId && m.Status == MemberStatus.Active)
            .Join(db.Tenants, m => m.TenantId, t => t.Id, (m, t) => new { Tenant = t, MemberId = m.Id })
            .OrderBy(x => x.Tenant.CreatedAt).ThenBy(x => x.Tenant.Id)
            .ToListAsync(cancellationToken);

        var memberIds = rows.Select(r => r.MemberId).ToList();
        var roles = (await db.MemberRoles.AsNoTracking().Where(r => memberIds.Contains(r.MemberId)).ToListAsync(cancellationToken))
            .GroupBy(r => r.MemberId).ToDictionary(g => g.Key, g => g.Select(r => r.RoleId).Order(StringComparer.Ordinal).ToList());

        var tenants = rows
            .Select(x => new MeTenantResponse(x.Tenant.Id, x.Tenant.Name, x.Tenant.Plan, x.Tenant.CreatedAt,
                roles.GetValueOrDefault(x.MemberId) ?? []))
            .ToList();

        return new MeResponse(userId, user.Email, user.Name, ResolveLocale(user.Locale), tenants);
    }

    private static string ResolveLocale(string? claim)
    {
        var language = claim?.Split('-', '_')[0].ToLowerInvariant();
        return language is not null && TenancyConstants.SupportedLocales.Contains(language)
            ? language
            : TenancyConstants.DefaultLocale;
    }
}

/// <summary>Turns pending e-mail invitations into active memberships when the invited person signs in.</summary>
internal sealed class TenantMutationForInvites(TenancyDbContext db, TenantMutation mutation, TimeProvider clock)
{
    public async Task AcceptPendingAsync(ICurrentUser user, CancellationToken ct)
    {
        // Only a verified e-mail address may claim an invitation.
        if (!user.EmailVerified || string.IsNullOrWhiteSpace(user.Email))
        {
            return;
        }

        var email = user.Email.Trim().ToLowerInvariant();
#pragma warning disable CA1862 // translated to SQL lower()
        var pending = await db.Members.AsNoTracking()
            .Where(m => m.Status == MemberStatus.Invited && m.UserId == null && m.Email != null && m.Email.ToLower() == email)
            .Select(m => new { m.Id, m.TenantId }).ToListAsync(ct);
#pragma warning restore CA1862

        foreach (var invite in pending)
        {
            await mutation.RunAsync(invite.TenantId, async () =>
            {
                var member = await db.Members.FirstOrDefaultAsync(m => m.Id == invite.Id && m.Status == MemberStatus.Invited && m.ExpiresAt > clock.GetUtcNow(), ct);
                if (member is not null)
                {
                    member.UserId = user.UserId;
                    member.Name = user.Name;
                    member.Status = MemberStatus.Active;
                }

                return 0;
            }, ct);
        }
    }
}
