using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Features.Roles;

/// <summary>OpenAPI <c>TenantRoleInput</c>.</summary>
internal sealed record RoleInput(string? Name, string? Description, string[]? Permissions);

internal sealed class RoleInputValidator : AbstractValidator<RoleInput>
{
    public RoleInputValidator(PermissionCatalog catalog)
    {
        RuleFor(x => x.Name).NotEmpty().Must(n => string.IsNullOrWhiteSpace(n) || n.Trim().Length <= TenancyConstants.RoleNameMaxLength)
            .WithMessage($"'Name' must be at most {TenancyConstants.RoleNameMaxLength} characters.");
        RuleFor(x => x.Description).MaximumLength(TenancyConstants.RoleDescriptionMaxLength);
        RuleFor(x => x.Permissions).NotNull();
        RuleForEach(x => x.Permissions).Must(catalog.IsKnown).WithMessage("Unknown permission '{PropertyValue}'.");
    }
}

/// <summary>GET/POST /roles, PUT/DELETE /roles/{role_id}.</summary>
internal sealed class RoleEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/roles", async (ICurrentTenant tenant, RoleStore roles, CancellationToken ct) =>
                TypedResults.Ok(await roles.ListAsync((await tenant.GetAsync(ct)).TenantId, ct)))
            .RequirePermission(TenancyPermissions.Roles.Read)
            .WithName("getRoles").WithTags(TenancyConstants.Tag).WithSummary("Tenant roles (built-in and custom)");

        routes.MapPost("/roles", async (RoleInput input, RoleCommands commands, CancellationToken ct) =>
                HttpResults.Created(await commands.CreateAsync(input, ct)))
            .RequirePermission(TenancyPermissions.Roles.Manage)
            .WithValidation<RoleInput>()
            .WithName("postRoles").WithTags(TenancyConstants.Tag).WithSummary("Create a custom role");

        routes.MapPut("/roles/{roleId}", async (string roleId, RoleInput input, RoleCommands commands, CancellationToken ct) =>
                TypedResults.Ok(await commands.UpdateAsync(roleId, input, ct)))
            .RequirePermission(TenancyPermissions.Roles.Manage)
            .WithValidation<RoleInput>()
            .WithName("putRoles").WithTags(TenancyConstants.Tag).WithSummary("Change a custom role");

        routes.MapDelete("/roles/{roleId}", async (string roleId, RoleCommands commands, CancellationToken ct) =>
            {
                await commands.DeleteAsync(roleId, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(TenancyPermissions.Roles.Manage)
            .WithName("deleteRoles").WithTags(TenancyConstants.Tag).WithSummary("Delete a custom role");
    }
}

internal sealed class RoleCommands(
    ICurrentTenant tenant, ICurrentUser user, IAuthorizer authorizer, TenancyDbContext db, TenantMutation mutation,
    IPrefixedIdGenerator ids, TimeProvider clock)
{
    public async Task<RoleResponse> CreateAsync(RoleInput input, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var name = input.Name!.Trim();
        var permissions = input.Permissions!.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        await RoleStore.EnsureCallerHoldsAsync(authorizer, Subject.ForUser(tenantId, user.UserId), permissions, ct);

        return await mutation.RunAsync(tenantId, async () =>
        {
            await EnsureNameFreeAsync(tenantId, name, null, ct);
            var role = new CustomRole
            {
                Id = ids.Create(TenancyConstants.IdPrefixes.Role),
                TenantId = tenantId,
                Name = name,
                Description = input.Description?.Trim(),
                Permissions = permissions,
                CreatedAt = clock.GetUtcNow(),
            };
            db.Roles.Add(role);
            return new RoleResponse(role.Id, role.Name, role.Description, permissions, false, 0);
        }, ct);
    }

    public async Task<RoleResponse> UpdateAsync(string roleId, RoleInput input, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        EnsureNotBuiltIn(roleId);
        var permissions = input.Permissions!.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var name = input.Name!.Trim();

        return await mutation.RunAsync(tenantId, async () =>
        {
            var role = await db.Roles.FirstOrDefaultAsync(r => r.TenantId == tenantId && r.Id == roleId, ct)
                ?? throw Problems.NotFound("Role not found");
            // Changing a role changes what its members can do: the caller must hold both the old and the new permissions.
            await RoleStore.EnsureCallerHoldsAsync(authorizer, Subject.ForUser(tenantId, user.UserId),
                role.Permissions.Union(permissions), ct);
            await EnsureNameFreeAsync(tenantId, name, roleId, ct);

            role.Name = name;
            role.Description = input.Description?.Trim();
            role.Permissions = permissions;
            var members = await db.MemberRoles.CountAsync(r => r.TenantId == tenantId && r.RoleId == roleId, ct);
            return new RoleResponse(role.Id, role.Name, role.Description, permissions, false, members);
        }, ct);
    }

    public async Task DeleteAsync(string roleId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        EnsureNotBuiltIn(roleId);

        await mutation.RunAsync(tenantId, async () =>
        {
            var role = await db.Roles.FirstOrDefaultAsync(r => r.TenantId == tenantId && r.Id == roleId, ct)
                ?? throw Problems.NotFound("Role not found");
            await RoleStore.EnsureCallerHoldsAsync(authorizer, Subject.ForUser(tenantId, user.UserId), role.Permissions, ct);

            // The role disappears from its members and from every grant that targeted it.
            db.MemberRoles.RemoveRange(await db.MemberRoles.Where(r => r.TenantId == tenantId && r.RoleId == roleId).ToListAsync(ct));
            var roleKind = SubjectKinds.Role;
            db.Grants.RemoveRange(await db.Grants
                .Where(g => g.TenantId == tenantId && g.SubjectType == roleKind && g.SubjectId == roleId).ToListAsync(ct));
            db.Roles.Remove(role);
            return 0;
        }, ct);
    }

    private static void EnsureNotBuiltIn(string roleId)
    {
        if (BuiltInRoles.IsBuiltIn(roleId))
        {
            throw Problems.Conflict(TenancyProblems.BuiltInRoleImmutable, "Built-in roles cannot be changed");
        }
    }

    private async Task EnsureNameFreeAsync(string tenantId, string name, string? exceptRoleId, CancellationToken ct)
    {
#pragma warning disable CA1862 // translated to SQL lower(); StringComparison overloads are not translatable
        var lower = name.ToLowerInvariant();
        var taken = BuiltInRoles.IsBuiltIn(lower)
                    || await db.Roles.AnyAsync(r => r.TenantId == tenantId && r.Id != exceptRoleId && r.Name.ToLower() == lower, ct);
#pragma warning restore CA1862
        if (taken)
        {
            throw Problems.Conflict(TenancyProblems.RoleNameTaken, "Role name already in use");
        }
    }
}
