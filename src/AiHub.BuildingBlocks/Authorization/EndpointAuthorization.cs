using AiHub.BuildingBlocks.Errors;
using Iso.Access;
using AiHub.BuildingBlocks.Identity;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.BuildingBlocks.Authorization;

/// <summary>Endpoint metadata: the permission the endpoint requires (checked by the filter).</summary>
public sealed record PermissionRequirementMetadata(PermissionKey Permission);

/// <summary>Endpoint metadata: any authenticated user may call it (no tenant permission needed).</summary>
public sealed class AuthenticatedOnlyMetadata;

/// <summary>Resolves the resource an endpoint call targets (from the route, query or body).</summary>
public delegate ValueTask<ResourceRef?> ResourceSelector(EndpointFilterInvocationContext context);

public static class EndpointAuthorizationExtensions
{
    /// <summary>
    /// Requires a tenant-level permission. Call it before <c>WithValidation</c> so callers without access never see
    /// validation details.
    /// </summary>
    public static RouteHandlerBuilder RequirePermission(this RouteHandlerBuilder builder, PermissionKey permission) =>
        builder.RequirePermission(permission, null);

    /// <summary>Requires the permission on a resource (a tenant-level grant of it also satisfies the check).</summary>
    public static RouteHandlerBuilder RequirePermission(
        this RouteHandlerBuilder builder, PermissionKey permission, ResourceSelector? resource, bool deferStepUp = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new PermissionRequirementMetadata(permission), new StepUpRequestMetadata());
        builder.RequireAuthorization();
        builder.AddEndpointFilter(async (context, next) =>
        {
            await EnsureAllowedAsync(context.HttpContext, permission, resource is null ? null : () => resource(context), deferStepUp);
            return await next(context);
        });
        return builder;
    }

    /// <summary>Marks an endpoint that only needs a valid token (e.g. <c>/me</c>, creating a tenant).</summary>
    public static RouteHandlerBuilder RequireAuthenticatedOnly(this RouteHandlerBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.WithMetadata(new AuthenticatedOnlyMetadata());
        return builder.RequireAuthorization();
    }

    public static Task RequireStepUpAsync(HttpContext http, string scope, string user, PermissionKey permission,
        PermissionKey? additionalPermission = null) =>
        http.RequestServices.GetRequiredService<StepUp>().RequireAsync(http, scope, user, permission.Code, additionalPermission?.Code);

    /// <summary>Checks the same permission and resource rules for a verified linked-user integration.</summary>
    public static async Task EnsureAllowedAsync(HttpContext http, PermissionKey permission,
        Func<ValueTask<ResourceRef?>>? selector, bool deferStepUp = false)
    {
        var services = http.RequestServices;
        var ct = http.RequestAborted;

        var tenant = await services.GetRequiredService<ICurrentTenant>().GetAsync(ct);
        var user = services.GetRequiredService<ICurrentUser>();
        var resource = selector is null ? null : await selector();

        var decision = await services.GetRequiredService<IAuthorizer>()
            .ExplainAsync(Subject.ForUser(tenant.TenantId, user.UserId), permission, resource, ct);
        if (!decision.Allowed)
        {
            var target = resource is null ? string.Empty : $" on {resource}";
            throw Problems.Forbidden("Forbidden", $"Missing permission '{permission}'{target}.");
        }

        if (!deferStepUp)
        {
            await RequireStepUpAsync(http, tenant.TenantId, user.UserId, permission);
        }

        if (decision.Reason == DecisionReason.PlatformAdmin)
        {
            await services.GetRequiredService<IPlatformAuditLog>().RecordAsync(new PlatformAuditEntry(
                user.UserId, tenant.TenantId, permission.Code, resource?.ToString(), http.Request.Method,
                http.Request.Path, System.Diagnostics.Activity.Current?.TraceId.ToString()), ct);
        }
    }
}

/// <summary>Finds endpoints that carry no authorization decision (used by the architecture test).</summary>
public static class EndpointAudit
{
    public static IReadOnlyList<string> FindUnprotected(IEnumerable<Endpoint> endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        return endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<IHttpMethodMetadata>() is not null)
            .Where(e => e.Metadata.GetMetadata<PermissionRequirementMetadata>() is null
                        && e.Metadata.GetMetadata<AuthenticatedOnlyMetadata>() is null
                        && e.Metadata.GetMetadata<IAllowAnonymous>() is null)
            .Select(e => $"{string.Join(",", e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods)} {e.RoutePattern.RawText}")
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}
