using Microsoft.AspNetCore.Http;

namespace AiHub.BuildingBlocks.Http;

/// <summary>Header names used by the public API.</summary>
public static class HeaderNames
{
    public const string Tenant = "AIHub-Tenant";
    public const string IdempotencyKey = "Idempotency-Key";
    public const string IdempotencyReplayed = "Idempotency-Replayed";
}

/// <summary>Route prefixes of the public API.</summary>
public static class ApiRoutes
{
    public const string V1 = "/api/v1";
}

/// <summary>Authorization policy names. Real permission policies will be added by the authorization design.</summary>
public static class AuthPolicies
{
    public const string Authenticated = "authenticated";
}

public static class RealtimeRoutes
{
    public const string UiTests = "/hubs/ui-tests";
    public const string Tasks = "/hubs/tasks";
    public const string Runners = "/hubs/runners";
    public const string Notifications = "/hubs/notifications";
    public const string WorkItems = "/hubs/work-items";
    public const string AccessTokenQuery = "access_token";
    public const string TenantQuery = "tenant";

    /// <summary>The user-facing hubs (the browser cannot set headers on a WebSocket, so the token and tenant may arrive in the query).</summary>
    public static bool IsUserHub(PathString path) =>
        path.StartsWithSegments(UiTests) || path.StartsWithSegments(Tasks) || path.StartsWithSegments(Notifications) || path.StartsWithSegments(WorkItems);
}
