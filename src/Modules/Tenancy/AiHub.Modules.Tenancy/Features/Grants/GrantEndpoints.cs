using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Features.Shared;
using AiHub.Modules.Tenancy.Persistence;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Tenancy.Features.Grants;

/// <summary>OpenAPI <c>GrantInput</c>.</summary>
internal sealed record GrantInput(string? Subject, string? Resource, string? Role);

internal sealed class GrantInputValidator : AbstractValidator<GrantInput>
{
    public GrantInputValidator()
    {
        RuleFor(x => x.Subject).NotEmpty().Must(s => SubjectRef.TryParse(s, out _, out _))
            .WithMessage("Use the form user:<id>, role:<id> or api_key:<id>.");
        RuleFor(x => x.Resource).NotEmpty().Must(r => ResourceRef.TryParse(r, out _)).WithMessage("Use the form type:id.");
        RuleFor(x => x.Role).NotEmpty();
    }
}

/// <summary>GET/POST /grants and DELETE /grants/{grant_id}.</summary>
internal sealed class GrantEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/grants", async (string resource, ICurrentTenant tenant, ICurrentUser user, ITaskOwnership tasks, TenancyDbContext db, CancellationToken ct) =>
            {
                var target = ParseResource(resource);
                var tenantId = (await tenant.GetAsync(ct)).TenantId;
                await PrivateTaskResource.EnsureVisibleAsync(tasks, Subject.ForUser(tenantId, user.UserId), target, ct);
                var grants = await db.Grants.AsNoTracking()
                    .Where(g => g.TenantId == tenantId && g.ResourceType == target.Type && g.ResourceId == target.Id)
                    .OrderBy(g => g.CreatedAt).ThenBy(g => g.Id).ToListAsync(ct);
                return TypedResults.Ok(grants.Select(GrantResponse.From).ToList());
            })
            .RequirePermission(TenancyPermissions.Grants.Read, context =>
                ValueTask.FromResult<ResourceRef?>(ParseResource(context.HttpContext.Request.Query["resource"].ToString())))
            .WithName("getGrants").WithTags(TenancyConstants.Tag).WithSummary("Access given to a resource");

        routes.MapPost("/grants", async (GrantInput input, GrantCommands commands, CancellationToken ct) =>
                HttpResults.Created(await commands.CreateAsync(input, ct)))
            .RequirePermission(TenancyPermissions.Grants.Manage, context =>
                ValueTask.FromResult(context.Arguments.OfType<GrantInput>().FirstOrDefault() is { } input
                                     && ResourceRef.TryParse(input.Resource, out var target)
                    ? (ResourceRef?)target
                    : null))
            .WithValidation<GrantInput>()
            .WithName("postGrants").WithTags(TenancyConstants.Tag).WithSummary("Give access to a resource");

        routes.MapDelete("/grants/{grantId}", async (string grantId, GrantCommands commands, CancellationToken ct) =>
            {
                await commands.DeleteAsync(grantId, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(TenancyPermissions.Grants.Manage, async context =>
            {
                // The grant's own resource decides who may revoke it.
                var services = context.HttpContext.RequestServices;
                var tenantId = (await services.GetRequiredService<ICurrentTenant>().GetAsync(context.HttpContext.RequestAborted)).TenantId;
                var grantId = context.HttpContext.GetRouteValue("grantId")?.ToString();
                var grant = await services.GetRequiredService<TenancyDbContext>().Grants.AsNoTracking()
                    .FirstOrDefaultAsync(g => g.TenantId == tenantId && g.Id == grantId, context.HttpContext.RequestAborted);
                return grant is null ? (ResourceRef?)null : new ResourceRef(grant.ResourceType, grant.ResourceId);
            })
            .WithName("deleteGrants").WithTags(TenancyConstants.Tag).WithSummary("Revoke access");
    }

    private static ResourceRef ParseResource(string value) =>
        ResourceRef.TryParse(value, out var parsed) ? parsed : throw TenancyProblems.Invalid("resource", "Use the form type:id.");
}

internal sealed class GrantCommands(
    ICurrentTenant tenant, ICurrentUser user, TenancyDbContext db, TenantMutation mutation, PermissionCatalog catalog,
    IPrefixedIdGenerator ids, TimeProvider clock, ITaskOwnership tasks)
{
    public async Task<GrantResponse> CreateAsync(GrantInput input, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        if (!SubjectRef.TryParse(input.Subject, out var kind, out var subjectId)
            || !ResourceRef.TryParse(input.Resource, out var resource))
        {
            throw TenancyProblems.Invalid("subject", "Invalid subject or resource.");
        }

        await PrivateTaskResource.EnsureVisibleAsync(tasks, Subject.ForUser(tenantId, user.UserId), resource, ct);
        var role = input.Role!.Trim();

        if (!catalog.IsResourceType(resource.Type))
        {
            throw TenancyProblems.Invalid("resource", $"Unknown resource type '{resource.Type}'.");
        }

        if (catalog.ResourceRolePermissions(resource.Type, role) is null)
        {
            throw TenancyProblems.Invalid("role", $"Unknown role '{role}' for resource type '{resource.Type}'.");
        }

        return await mutation.RunAsync(tenantId, async () =>
        {
            await EnsureSubjectExistsAsync(tenantId, kind, subjectId, ct);
            var subjectType = kind.ToWire();
            if (await db.Grants.AnyAsync(g => g.TenantId == tenantId && g.SubjectType == subjectType && g.SubjectId == subjectId
                                              && g.ResourceType == resource.Type && g.ResourceId == resource.Id && g.Role == role, ct))
            {
                throw Problems.Conflict(TenancyProblems.GrantExists, "Grant already exists");
            }

            var grant = new Grant
            {
                Id = ids.Create(TenancyConstants.IdPrefixes.Grant),
                TenantId = tenantId,
                SubjectType = subjectType,
                SubjectId = subjectId,
                ResourceType = resource.Type,
                ResourceId = resource.Id,
                Role = role,
                GrantedBy = user.UserId,
                CreatedAt = clock.GetUtcNow(),
            };
            db.Grants.Add(grant);
            return GrantResponse.From(grant);
        }, ct);
    }

    public async Task DeleteAsync(string grantId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        await mutation.RunAsync(tenantId, async () =>
        {
            var grant = await db.Grants.FirstOrDefaultAsync(g => g.TenantId == tenantId && g.Id == grantId, ct)
                ?? throw Problems.NotFound("Grant not found");
            await PrivateTaskResource.EnsureVisibleAsync(tasks, Subject.ForUser(tenantId, user.UserId),
                new ResourceRef(grant.ResourceType, grant.ResourceId), ct);
            db.Grants.Remove(grant);
            return 0;
        }, ct);
    }

    private async Task EnsureSubjectExistsAsync(string tenantId, SubjectKind kind, string subjectId, CancellationToken ct)
    {
        var exists = kind switch
        {
            SubjectKind.User => await db.Members.AnyAsync(
                m => m.TenantId == tenantId && m.UserId == subjectId && m.Status == MemberStatus.Active, ct),
            SubjectKind.Role => BuiltInRoles.IsBuiltIn(subjectId)
                                || await db.Roles.AnyAsync(r => r.TenantId == tenantId && r.Id == subjectId, ct),
            _ => true, // API keys are not stored yet.
        };
        if (!exists)
        {
            throw TenancyProblems.Invalid("subject", "The subject does not exist in this tenant.");
        }
    }
}
