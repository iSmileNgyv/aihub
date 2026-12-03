using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Tenancy.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tenancy.Features.Shared;
using Iso.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Tenancy.Features.Permissions;

internal sealed record OperationView(string Code, string Module, string Description, bool RequiresStepUp, bool CanEditStepUp, bool PlatformScoped);
internal sealed record StepUpInput(bool? RequiresStepUp);
internal sealed record MyAccess(string TenantId, string UserId, IReadOnlyList<string> Roles, IReadOnlyList<string> Operations,
    IReadOnlyList<PermissionSource> Sources, string? Resource, long Version);

internal sealed class AccessEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/access/operations", async (ICurrentTenant tenant, ICurrentUser user, IOperationCatalog catalog,
            IAccessStore store, IAuthorizer authorizer, CancellationToken ct) =>
        {
            var scope = (await tenant.GetAsync(ct)).TenantId;
            var caller = Subject.ForUser(scope, user.UserId);
            var report = await authorizer.ReportAsync(caller, null, ct);
            var tenantOverrides = await store.GetStepUpOverridesAsync(scope, ct);
            var platformOverrides = await store.GetStepUpOverridesAsync(string.Empty, ct);
            return TypedResults.Ok(catalog.Operations.Select(operation => new OperationView(operation.Code, operation.Module,
                operation.Description, OperationPolicy.IsRequired(operation, operation.PlatformScoped ? platformOverrides : tenantOverrides),
                CanEdit(operation, report, user), operation.PlatformScoped)).ToArray());
        })
        .RequirePermission(TenancyPermissions.Roles.Read)
        .WithName("getAccessOperations").WithTags(TenancyConstants.Tag);

        routes.MapPut("/access/operations/{code}/step-up", async (string code, StepUpInput input, HttpContext http,
            ICurrentTenant tenant, ICurrentUser user, IOperationCatalog catalog, IAccessStore store, IAuthorizer authorizer,
            IPlatformAuditLog audit, CancellationToken ct) =>
        {
            var scope = (await tenant.GetAsync(ct)).TenantId;
            var operation = catalog.Operations.FirstOrDefault(operation => operation.Code == code)
                ?? throw Problems.NotFound("Operation not found");
            var report = await authorizer.ReportAsync(Subject.ForUser(scope, user.UserId), null, ct);
            if (!CanEdit(operation, report, user))
            {
                throw Problems.Forbidden("This operation's step-up policy cannot be changed by this user.");
            }

            var required = input.RequiresStepUp
                ?? throw TenancyProblems.Invalid("requires_step_up", "Choose whether to require step-up.");
            await EndpointAuthorizationExtensions.RequireStepUpAsync(http, scope, user.UserId, TenancyPermissions.StepUpPolicy);
            var policyScope = operation.PlatformScoped ? string.Empty : scope;
            await store.SetStepUpOverrideAsync(policyScope, operation.Code, required, ct);
            if (operation.PlatformScoped)
            {
                await audit.RecordAsync(new PlatformAuditEntry(user.UserId, null, TenancyPermissions.StepUpPolicy.Code,
                    operation.Code, http.Request.Method, http.Request.Path, System.Diagnostics.Activity.Current?.TraceId.ToString()), ct);
            }

            return TypedResults.NoContent();
        })
        .RequirePermission(TenancyPermissions.StepUpPolicy, null, deferStepUp: true)
        .WithName("putAccessOperationStepUp").WithTags(TenancyConstants.Tag);

        routes.MapGet("/me/access", async (string? resource, ICurrentTenant tenant, ICurrentUser user,
            IAuthorizer authorizer, ITaskOwnership tasks, CancellationToken ct) =>
        {
            ResourceRef? target = resource is null ? null : ResourceRef.TryParse(resource, out var parsed)
                ? parsed
                : throw TenancyProblems.Invalid("resource", "Use the form type:id.");
            var scope = (await tenant.GetAsync(ct)).TenantId;
            var caller = Subject.ForUser(scope, user.UserId);
            await PrivateTaskResource.EnsureVisibleAsync(tasks, caller, target, ct);
            var report = await authorizer.ReportAsync(caller, target, ct, explain: true);
            var operations = target is null ? report.TenantPermissions : report.ResourcePermissions;
            return TypedResults.Ok(new MyAccess(scope, user.UserId, report.RoleIds, operations, report.Sources, target?.ToString(), report.Version));
        })
        .RequireAuthenticatedOnly()
        .WithName("getMeAccess").WithTags(TenancyConstants.Tag);
    }

    private static bool CanEdit(Operation operation, AccessReport report, ICurrentUser user) =>
        !operation.AlwaysRequiresStepUp && (user.IsPlatformAdmin || (!operation.PlatformScoped &&
            (report.RoleIds.Contains(BuiltInRoles.Owner) || report.RoleIds.Contains(BuiltInRoles.Admin))));
}
