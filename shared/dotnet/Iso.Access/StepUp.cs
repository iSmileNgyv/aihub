using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace Iso.Access;

public enum TotpResult { Valid, Invalid, NotEnrolled, RateLimited, Unavailable }

public interface IStepUpVerifier
{
    Task<TotpResult> CheckAsync(HttpContext http, string? code, CancellationToken ct);
    string EnrollmentUrl { get; }
}

public interface IStepUpChallenges
{
    Task IssueAsync(string challenge, string fingerprint, DateTimeOffset now, DateTimeOffset expires, CancellationToken ct);
    Task<bool> ConsumeAsync(string challenge, string fingerprint, DateTimeOffset now, CancellationToken ct);
}

public sealed class StepUpException(int status, string code, string message, string? challenge = null,
    int? expiresIn = null, string? enrollmentUrl = null) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
    public string? Challenge { get; } = challenge;
    public int? ExpiresIn { get; } = expiresIn;
    public string? EnrollmentUrl { get; } = enrollmentUrl;
}

public sealed class StepUp(OperationPolicy policy, IStepUpChallenges challenges, IStepUpVerifier verifier, TimeProvider clock)
{
    public const string ChallengeHeader = "X-Two-Factor-Challenge";
    public const string CodeHeader = "X-Two-Factor-Code";
    public const string Required = "step_up_required";
    public const string Invalid = "step_up_invalid";
    public const string EnrollmentRequired = "step_up_enrollment_required";
    private const int LifetimeSeconds = 120;

    public async Task RequireAsync(HttpContext http, string scope, string user, string operation, string? additionalOperation = null)
    {
        var ct = http.RequestAborted;
        if (!await policy.RequiresStepUpAsync(scope, operation, ct)
            && (additionalOperation is null || !await policy.RequiresStepUpAsync(scope, additionalOperation, ct)))
        {
            return;
        }

        var binding = additionalOperation is null ? operation : $"{operation}\n{additionalOperation}";
        var request = http.Request;
        var hasChallenge = request.Headers.TryGetValue(ChallengeHeader, out var challenge);
        var hasCode = request.Headers.TryGetValue(CodeHeader, out var code);
        if (hasChallenge || hasCode)
        {
            var value = code.ToString();
            if (challenge.Count != 1 || challenge[0]?.Length != 64 || code.Count != 1
                || value.Length != 6 || !value.All(char.IsAsciiDigit)
                || !await challenges.ConsumeAsync(challenge.ToString(), await FingerprintAsync(request, scope, user, binding, ct),
                    clock.GetUtcNow(), ct))
            {
                throw InvalidProof();
            }

            switch (await verifier.CheckAsync(http, value, ct))
            {
                case TotpResult.Valid:
                    return;
                case TotpResult.Unavailable:
                    throw Unavailable();
                case TotpResult.NotEnrolled:
                    throw Enroll();
                case TotpResult.RateLimited:
                    throw new StepUpException(429, "step_up_rate_limited", "Too many verification attempts.");
                default:
                    throw InvalidProof();
            }
        }

        var enrollment = await verifier.CheckAsync(http, null, ct);
        if (enrollment == TotpResult.NotEnrolled)
        {
            throw Enroll();
        }

        if (enrollment != TotpResult.Valid)
        {
            throw Unavailable();
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var fingerprint = await FingerprintAsync(request, scope, user, binding, ct);
        var now = clock.GetUtcNow();
        await challenges.IssueAsync(token, fingerprint, now, now.AddSeconds(LifetimeSeconds), ct);
        throw new StepUpException(428, Required, "Enter your authenticator code.", token, LifetimeSeconds);
    }

    private static StepUpException Unavailable() =>
        new(503, "step_up_unavailable", "Identity verification is temporarily unavailable.");

    public static StepUpException InvalidProof() =>
        new(422, Invalid, "The challenge or authenticator code is invalid, expired, or already used.");

    private StepUpException Enroll() =>
        new(403, EnrollmentRequired, "Set up an authenticator to continue.", enrollmentUrl: verifier.EnrollmentUrl);

    public static async Task<string> FingerprintAsync(HttpRequest request, string scope, string user, string operation,
        CancellationToken ct)
    {
        if (!request.Body.CanSeek)
        {
            throw new InvalidOperationException("Enable request buffering before endpoint binding.");
        }

        var position = request.Body.Position;
        try
        {
            request.Body.Position = 0;
            var bodyHash = Convert.ToHexString(await SHA256.HashDataAsync(request.Body, ct));
            var target = request.HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
            if (string.IsNullOrEmpty(target))
            {
                target = $"{request.PathBase}{request.Path}{request.QueryString}";
            }
            var fields = new[]
            {
                scope, user, operation, request.Method, target, request.ContentType ?? "",
                request.Headers["Idempotency-Key"].ToString(), bodyHash,
            };
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(fields)));
        }
        finally
        {
            request.Body.Position = position;
        }
    }
}

public sealed class StepUpRequestMetadata;

public sealed class StepUpFilter(Func<HttpContext, string> scope, Func<HttpContext, string> user, string operation)
    : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        await http.RequestServices.GetRequiredService<StepUp>().RequireAsync(http, scope(http), user(http), operation);
        return await next(context);
    }
}

public static class StepUpExtensions
{
    public static IApplicationBuilder UseStepUpRequestBuffering(this IApplicationBuilder app) =>
        app.Use((http, next) =>
        {
            if (http.GetEndpoint()?.Metadata.GetMetadata<StepUpRequestMetadata>() is not null)
            {
                http.Request.EnableBuffering();
            }

            return next(http);
        });
}
