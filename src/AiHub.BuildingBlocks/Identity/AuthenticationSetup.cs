using AiHub.BuildingBlocks.Http;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AiHub.BuildingBlocks.Identity;

/// <summary>JWT bearer settings (Keycloak).</summary>
public sealed class AuthOptions
{
    public const string SectionName = "Authentication";

    /// <summary>OIDC issuer, e.g. <c>http://localhost:8180/realms/iso</c>.</summary>
    public string Authority { get; set; } = string.Empty;

    public string Audience { get; set; } = "aihub-api";

    public bool RequireHttpsMetadata { get; set; } = true;
}

internal static class AuthenticationSetup
{
    /// <summary>
    /// Registers JWT bearer authentication and a fallback policy that requires an authenticated user.
    /// Permission policies are intentionally not defined yet; add them through <c>AddAuthorizationBuilder()</c>.
    /// </summary>
    public static IServiceCollection AddAiHubAuthentication(this IServiceCollection services)
    {
        services.AddOptions<AuthOptions>()
            .BindConfiguration(AuthOptions.SectionName)
            .Validate(o => !string.IsNullOrWhiteSpace(o.Authority), "Authentication:Authority is required.")
            .ValidateOnStart();

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
        services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
            .Configure<IOptions<AuthOptions>>((jwt, auth) =>
            {
                jwt.Authority = auth.Value.Authority;
                jwt.Audience = auth.Value.Audience;
                jwt.RequireHttpsMetadata = auth.Value.RequireHttpsMetadata;
                jwt.MapInboundClaims = false;
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(AuthPolicies.Authenticated, p => p.RequireAuthenticatedUser())
            .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());

        return services;
    }
}
