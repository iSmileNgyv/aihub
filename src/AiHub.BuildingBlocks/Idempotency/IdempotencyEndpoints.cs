using AiHub.BuildingBlocks.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AiHub.BuildingBlocks.Idempotency;

internal sealed record TenantIdempotencyMetadata(Func<HttpContext, ResourceRef>? Resource);
internal sealed class DisableIdempotencyMetadata;
internal sealed record IdempotencyAccessCheck(Func<HttpContext, Task> Check);

public static class IdempotencyEndpoints
{
    /// <summary>Includes the resolved tenant in request identity and reapplies tenant permission before replays.</summary>
    public static RouteHandlerBuilder WithTenantIdempotency(this RouteHandlerBuilder endpoint,
        Func<HttpContext, ResourceRef>? resource = null) =>
        endpoint.WithMetadata(new TenantIdempotencyMetadata(resource));

    /// <summary>Checks access before using the idempotency cache, including responses from earlier releases.</summary>
    public static RouteHandlerBuilder WithIdempotencyAccessCheck(this RouteHandlerBuilder endpoint,
        Func<HttpContext, Task> check) =>
        endpoint.WithMetadata(new IdempotencyAccessCheck(check));

    /// <summary>Skips request hashing for endpoints accepting secrets.</summary>
    public static RouteHandlerBuilder WithoutIdempotency(this RouteHandlerBuilder endpoint) =>
        endpoint.WithMetadata(new DisableIdempotencyMetadata());
}
