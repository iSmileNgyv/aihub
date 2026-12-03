using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tenancy.Features.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Tenancy.Features.Permissions;

internal sealed record CatalogResourceRole(string ResourceType, string Role, IReadOnlyList<string> Permissions);

internal sealed record PermissionCatalogResponse(
    IReadOnlyList<CatalogEntry> Permissions, IReadOnlyList<CatalogResourceRole> ResourceRoles);

internal sealed record ResourceAccessResponse(string Ref, IReadOnlyList<string> Roles, IReadOnlyList<string> Permissions);

internal sealed record EffectivePermissionsResponse(
    string TenantId, bool PlatformAdmin, IReadOnlyList<string> Permissions, ResourceAccessResponse? Resource, long Version, IReadOnlyList<PermissionSource> Sources);

/// <summary>GET /permissions (catalog from code) and GET /me/permissions (what the caller can do now).</summary>
internal sealed class PermissionEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/permissions", (PermissionCatalog catalog) =>
                TypedResults.Ok(new PermissionCatalogResponse(catalog.Permissions,
                    catalog.ResourceRoles.Select(r => new CatalogResourceRole(r.ResourceType, r.Role,
                        r.Permissions.Select(p => p.Code).ToList())).ToList())))
            .RequirePermission(TenancyPermissions.Roles.Read)
            .WithName("getPermissions").WithTags(TenancyConstants.Tag).WithSummary("Permission catalog and resource roles");

        // Any member may ask what they can do; non-members are rejected while the tenant is resolved.
        routes.MapGet("/me/permissions", async (string? resource, bool? explain, ICurrentTenant tenant, ICurrentUser user,
                IAuthorizer authorizer, ITaskOwnership tasks, CancellationToken ct) =>
            {
                ResourceRef? target = null;
                if (resource is not null)
                {
                    target = ResourceRef.TryParse(resource, out var parsed)
                        ? parsed
                        : throw TenancyProblems.Invalid("resource", "Use the form type:id.");
                }

                var context = await tenant.GetAsync(ct);
                var caller = Subject.ForUser(context.TenantId, user.UserId);
                await PrivateTaskResource.EnsureVisibleAsync(tasks, caller, target, ct);
                var report = await authorizer.ReportAsync(caller, target, ct, explain == true);
                return TypedResults.Ok(new EffectivePermissionsResponse(
                    context.TenantId, report.PlatformAdmin, report.TenantPermissions,
                    target is null ? null : new ResourceAccessResponse(target.Value.ToString(), report.ResourceRoles, report.ResourcePermissions),
                    report.Version, report.Sources));
            })
            .RequireAuthenticatedOnly()
            .WithName("getMePermissions").WithTags(TenancyConstants.Tag).WithSummary("Effective permissions of the caller");
    }
}
