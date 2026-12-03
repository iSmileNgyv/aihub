using System.Net;
using System.Net.Http.Headers;
using Iso.Access;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace AiHub.BuildingBlocks.Identity;

internal sealed class KeycloakStepUpVerifier(HttpClient client, IConfiguration configuration) : IStepUpVerifier
{
    private string Authority => configuration["Authentication:Authority"]?.TrimEnd('/')
        ?? throw new InvalidOperationException("Authentication:Authority is missing.");

    public string EnrollmentUrl => $"{Authority}/account/#/security/signingin";

    public async Task<TotpResult> CheckAsync(HttpContext http, string? code, CancellationToken ct)
    {
        if (!AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var auth)
            || !auth.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase))
        {
            throw new StepUpException(403, StepUp.EnrollmentRequired, "Sign in with your ISO account to continue.",
                enrollmentUrl: EnrollmentUrl);
        }

        using var request = new HttpRequestMessage(code is null ? HttpMethod.Get : HttpMethod.Post, $"{Authority}/iso-step-up");
        request.Headers.Authorization = auth;
        if (code is not null)
        {
            request.Content = new FormUrlEncodedContent([new("code", code)]);
        }

        HttpStatusCode status;
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            status = response.StatusCode;
        }
        catch (HttpRequestException)
        {
            throw Unavailable();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw Unavailable();
        }

        return status switch
        {
            HttpStatusCode.NoContent => TotpResult.Valid,
            HttpStatusCode.Conflict => TotpResult.NotEnrolled,
            HttpStatusCode.UnprocessableEntity => TotpResult.Invalid,
            HttpStatusCode.TooManyRequests => TotpResult.RateLimited,
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
                throw new StepUpException(401, "step_up_identity_expired", "Sign in again to verify your authenticator."),
            _ => throw Unavailable(),
        };
    }

    private static StepUpException Unavailable() =>
        new(503, "step_up_unavailable", "Authenticator verification is temporarily unavailable.");
}
