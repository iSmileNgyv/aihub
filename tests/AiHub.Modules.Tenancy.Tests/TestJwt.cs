using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AiHub.Modules.Tenancy.Tests;

/// <summary>Signs access tokens for tests so no Keycloak is needed.</summary>
internal static class TestJwt
{
    public const string Issuer = "http://test-issuer/realms/iso";
    public const string Audience = "aihub-api";

    public static readonly SymmetricSecurityKey Key =
        new(Encoding.UTF8.GetBytes("test-signing-key-test-signing-key-0123456789"));

    public static string Create(
        string subject,
        string? email = null,
        string? name = null,
        string? locale = null,
        string audience = Audience,
        bool emailVerified = true)
    {
        var claims = new Dictionary<string, object> { ["sub"] = subject };
        if (email is not null)
        {
            claims["email"] = email;
            claims["email_verified"] = emailVerified;
        }

        if (name is not null) claims["name"] = name;
        if (locale is not null) claims["locale"] = locale;

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Claims = claims,
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(Key, SecurityAlgorithms.HmacSha256),
        });
    }
}
