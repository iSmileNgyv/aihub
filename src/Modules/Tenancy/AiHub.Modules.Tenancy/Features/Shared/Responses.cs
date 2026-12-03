using AiHub.Modules.Tenancy.Contracts;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Features.Shared;

/// <summary>OpenAPI <c>Tenant</c>.</summary>
internal sealed record TenantResponse(string Id, string Name, string Plan, DateTimeOffset CreatedAt);

/// <summary>Tenant with the caller's role ids, as listed by <c>/me</c>.</summary>
internal sealed record MeTenantResponse(string Id, string Name, string Plan, DateTimeOffset CreatedAt, IReadOnlyList<string> Roles);

/// <summary>OpenAPI <c>Member</c>.</summary>
internal sealed record MemberResponse(string? UserId, string? Email, string? Name, IReadOnlyList<string> Roles, MemberStatus Status, string? InvitationId = null);

/// <summary>OpenAPI <c>TenantRole</c>.</summary>
internal sealed record RoleResponse(
    string Id, string Name, string? Description, IReadOnlyList<string> Permissions, bool Builtin, int MemberCount);

/// <summary>OpenAPI <c>Grant</c>.</summary>
internal sealed record GrantResponse(
    string Id, string Subject, string Resource, string Role, string GrantedBy, DateTimeOffset CreatedAt)
{
    public static GrantResponse From(Grant g) => new(g.Id, $"{g.SubjectType}:{g.SubjectId}",
        $"{g.ResourceType}:{g.ResourceId}", g.Role, g.GrantedBy, g.CreatedAt);
}

/// <summary>Problem codes specific to the tenancy module.</summary>
internal static class TenancyProblems
{
    public const string MemberExists = "member_exists";
    public const string LastOwner = "last_owner";
    public const string RoleNameTaken = "role_name_taken";
    public const string BuiltInRoleImmutable = "builtin_role_immutable";
    public const string GrantExists = "grant_exists";

    public static ProblemException Invalid(string field, string message) =>
        Problems.Validation(new Dictionary<string, string[]> { [field] = [message] });
}

/// <summary>Reads and validates tenant roles (built-in from the catalog, custom from the database).</summary>
internal sealed class RoleStore(TenancyDbContext db, PermissionCatalog catalog)
{
    public async Task<IReadOnlyList<RoleResponse>> ListAsync(string tenantId, CancellationToken ct)
    {
        var counts = await db.MemberRoles.AsNoTracking().Where(r => r.TenantId == tenantId)
            .GroupBy(r => r.RoleId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        var custom = await db.Roles.AsNoTracking().Where(r => r.TenantId == tenantId).OrderBy(r => r.Name).ToListAsync(ct);

        var result = BuiltInRoles.All.Select(id => new RoleResponse(id, id, BuiltInRoles.Description(id),
            catalog.BuiltInRolePermissions(id)!.Order(StringComparer.Ordinal).ToList(), true, counts.GetValueOrDefault(id)))
            .ToList();
        result.AddRange(custom.Select(r => new RoleResponse(r.Id, r.Name, r.Description,
            r.Permissions.Where(catalog.IsKnown).Order(StringComparer.Ordinal).ToList(), false, counts.GetValueOrDefault(r.Id))));
        return result;
    }

    /// <summary>Permissions of every given role id; an unknown id is a validation error on <paramref name="field"/>.</summary>
    public async Task<Dictionary<string, IReadOnlySet<string>>> ResolveAsync(
        string tenantId, IEnumerable<string> roleIds, string field, CancellationToken ct)
    {
        var ids = roleIds.Distinct(StringComparer.Ordinal).ToList();
        var customIds = ids.Where(i => !BuiltInRoles.IsBuiltIn(i)).ToList();
        var custom = await db.Roles.AsNoTracking().Where(r => r.TenantId == tenantId && customIds.Contains(r.Id))
            .ToDictionaryAsync(r => r.Id, r => r.Permissions, ct);

        var result = new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal);
        foreach (var id in ids)
        {
            var permissions = catalog.BuiltInRolePermissions(id)
                ?? (custom.TryGetValue(id, out var p) ? p.Where(catalog.IsKnown).SelectMany(TenancyPermissions.Members.Expand).ToHashSet(StringComparer.Ordinal) : null);
            result[id] = permissions ?? throw TenancyProblems.Invalid(field, $"Unknown role '{id}'.");
        }

        return result;
    }

    /// <summary>The caller may only hand out (or take away) permissions they hold themselves; this blocks privilege escalation.</summary>
    public static async Task EnsureCallerHoldsAsync(
        IAuthorizer authorizer, Subject caller, IEnumerable<string> permissions, CancellationToken ct)
    {
        foreach (var code in permissions.Distinct(StringComparer.Ordinal))
        {
            if (!await authorizer.CanAsync(caller, new PermissionKey(code), null, ct))
            {
                throw Problems.Forbidden("Forbidden", $"You cannot grant or revoke permission '{code}' because you do not hold it.");
            }
        }
    }
}

/// <summary>Builds <see cref="MemberResponse"/>s (one query for all role assignments).</summary>
internal static class MemberMapper
{
    public static async Task<List<MemberResponse>> ToResponsesAsync(TenancyDbContext db, IReadOnlyList<Member> members, CancellationToken ct)
    {
        var ids = members.Select(m => m.Id).ToList();
        var roles = (await db.MemberRoles.AsNoTracking().Where(r => ids.Contains(r.MemberId)).ToListAsync(ct))
            .GroupBy(r => r.MemberId).ToDictionary(g => g.Key, g => g.Select(r => r.RoleId).Order(StringComparer.Ordinal).ToList());
        return members.Select(m => new MemberResponse(m.UserId, m.Email, m.Name,
            roles.GetValueOrDefault(m.Id) ?? [], m.Status, m.Status == MemberStatus.Invited ? m.InvitationId : null)).ToList();
    }
}

/// <summary>Shared HTTP result helpers.</summary>
internal static class HttpResults
{
    public static IResult Created<T>(T body) => Microsoft.AspNetCore.Http.Results.Json(body, statusCode: StatusCodes.Status201Created);
}
