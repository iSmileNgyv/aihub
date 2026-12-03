using System.Security.Claims;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using Microsoft.AspNetCore.Http;

namespace AiHub.BuildingBlocks.Identity;

/// <summary>Claim types of the Keycloak access token.</summary>
public static class TokenClaims
{
    public const string Subject = "sub";
    public const string Email = "email";
    public const string Name = "name";
    public const string PreferredUsername = "preferred_username";
    public const string Locale = "locale";
    public const string EmailVerified = "email_verified";
}

/// <summary>The authenticated caller, read from the access token.</summary>
public interface ICurrentUser
{
    bool IsAuthenticated { get; }

    /// <summary>Stable identity subject; throws when the caller is not authenticated.</summary>
    string UserId { get; }

    string? Email { get; }
    string? Name { get; }
    string? Locale { get; }

    /// <summary>Platform admin flag (config-driven); independent of tenant roles.</summary>
    bool IsPlatformAdmin { get; }

    /// <summary>True when the token says the e-mail address was verified.</summary>
    bool EmailVerified { get; }
}

/// <summary>The tenant a request is scoped to, after membership was verified.</summary>
public sealed record TenantContext(string TenantId, bool ViaPlatformAdmin);

/// <summary>
/// Resolves the tenant of the request from the <c>AIHub-Tenant</c> header (optional when the user has exactly one
/// tenant) and verifies membership: a non-member gets 403 <c>forbidden</c>.
/// </summary>
public interface ICurrentTenant
{
    Task<TenantContext> GetAsync(CancellationToken cancellationToken);
}

internal sealed class CurrentUser(IHttpContextAccessor accessor, IPlatformAdmins platformAdmins) : ICurrentUser
{
    private ClaimsPrincipal? Principal => accessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public string UserId => Principal?.FindFirst(TokenClaims.Subject)?.Value
        ?? throw new InvalidOperationException("No authenticated user in the current context.");

    public string? Email => Principal?.FindFirst(TokenClaims.Email)?.Value;

    public string? Name => Principal?.FindFirst(TokenClaims.Name)?.Value
        ?? Principal?.FindFirst(TokenClaims.PreferredUsername)?.Value;

    public string? Locale => Principal?.FindFirst(TokenClaims.Locale)?.Value;

    public bool IsPlatformAdmin => IsAuthenticated && platformAdmins.IsPlatformAdmin(UserId);

    public bool EmailVerified =>
        bool.TryParse(Principal?.FindFirst(TokenClaims.EmailVerified)?.Value, out var verified) && verified;
}

internal sealed class CurrentTenant(
    IHttpContextAccessor accessor,
    ICurrentUser user,
    IMembershipDirectory directory,
    IPlatformAuditLog audit) : ICurrentTenant
{
    private const int MaxLength = 64;
    private Task<TenantContext>? resolved;

    public Task<TenantContext> GetAsync(CancellationToken cancellationToken) => resolved ??= ResolveAsync(cancellationToken);

    private async Task<TenantContext> ResolveAsync(CancellationToken ct)
    {
        var http = accessor.HttpContext ?? throw new InvalidOperationException("No HTTP context.");
        var header = http.Request.Headers[HeaderNames.Tenant].ToString().Trim();
        if (header.Length == 0 && RealtimeRoutes.IsUserHub(http.Request.Path))
        {
            header = http.Request.Query[RealtimeRoutes.TenantQuery].ToString().Trim();
        }

        var userId = user.UserId;

        if (string.IsNullOrEmpty(header))
        {
            var tenants = await directory.ActiveTenantIdsAsync(userId, ct);
            return tenants.Count switch
            {
                1 => new TenantContext(tenants[0], false),
                0 => throw Problems.Forbidden("Forbidden", "You are not a member of any tenant."),
                _ => throw Problems.BadRequest(ProblemCodes.TenantRequired, "Tenant required",
                    $"Send the {HeaderNames.Tenant} header: you belong to several tenants."),
            };
        }

        if (header.Length > MaxLength)
        {
            throw Problems.BadRequest(ProblemCodes.TenantInvalid, "Invalid tenant", $"Invalid {HeaderNames.Tenant} header.");
        }

        if (await directory.IsActiveMemberAsync(header, userId, ct))
        {
            return new TenantContext(header, false);
        }

        // Same answer for "no such tenant" and "not a member": do not reveal which tenants exist.
        if (user.IsPlatformAdmin && await directory.TenantExistsAsync(header, ct))
        {
            await audit.RecordAsync(new PlatformAuditEntry(userId, header, PlatformAuditActions.TenantAccess, null,
                http.Request.Method, http.Request.Path, System.Diagnostics.Activity.Current?.TraceId.ToString()), ct);
            return new TenantContext(header, true);
        }

        throw Problems.Forbidden("Forbidden", "You are not a member of this tenant.");
    }
}

/// <summary>Action names written to the platform audit log by the building blocks.</summary>
public static class PlatformAuditActions
{
    public const string TenantAccess = "tenant.access";
}
