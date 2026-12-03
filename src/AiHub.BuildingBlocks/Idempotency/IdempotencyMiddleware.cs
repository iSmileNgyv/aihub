using System.Security.Cryptography;
using System.Text;
using Iso.Access;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.BuildingBlocks.Idempotency;

/// <summary>
/// Replays the stored response for a repeated POST with the same <c>Idempotency-Key</c> (24 hours).
/// Runs after authentication; keys are scoped per user. Server errors are not stored, so they can be retried.
/// </summary>
internal sealed class IdempotencyMiddleware(RequestDelegate next)
{
    private const int MaxKeyLength = 128;

    public async Task InvokeAsync(HttpContext context, IdempotencyStore store)
    {
        var endpoint = context.GetEndpoint();
        if (endpoint?.Metadata.GetMetadata<DisableIdempotencyMetadata>() is not null
            || !HttpMethods.IsPost(context.Request.Method)
            || !context.Request.Headers.TryGetValue(HeaderNames.IdempotencyKey, out var values)
            || string.IsNullOrWhiteSpace(values.ToString()))
        {
            await next(context);
            return;
        }

        if (endpoint?.Metadata.GetMetadata<IdempotencyAccessCheck>() is { } access)
            await access.Check(context);

        var key = values.ToString().Trim();
        if (key.Length > MaxKeyLength)
        {
            throw Problems.BadRequest(ProblemCodes.IdempotencyKeyInvalid, "Invalid Idempotency-Key",
                $"The key must be at most {MaxKeyLength} characters.");
        }

        var ct = context.RequestAborted;
        var scope = context.User.FindFirst(TokenClaims.Subject)?.Value ?? "anonymous";
        var tenantMetadata = endpoint?.Metadata.GetMetadata<TenantIdempotencyMetadata>();
        var tenantId = tenantMetadata is not null
            ? (await context.RequestServices.GetRequiredService<ICurrentTenant>().GetAsync(ct)).TenantId
            : null;
        var hash = await HashRequestAsync(context.Request, tenantId, ct);

        var (result, stored) = await store.ClaimAsync(scope, key, hash, ct);
        switch (result)
        {
            case ClaimResult.Mismatch:
                throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ProblemCodes.IdempotencyKeyReused,
                    "Idempotency-Key reused", "The key was already used with a different request.");
            case ClaimResult.InProgress:
                throw Problems.Conflict(ProblemCodes.IdempotencyInProgress, "Request in progress",
                    "A request with this Idempotency-Key is still being processed.");
            case ClaimResult.Completed:
                if (context.Request.Headers.ContainsKey(StepUp.ChallengeHeader)
                    || context.Request.Headers.ContainsKey(StepUp.CodeHeader))
                {
                    throw StepUp.InvalidProof();
                }

                if (tenantMetadata is not null)
                {
                    var permission = endpoint!.Metadata.GetRequiredMetadata<PermissionRequirementMetadata>().Permission;
                    var resource = tenantMetadata.Resource?.Invoke(context);
                    await EndpointAuthorizationExtensions.EnsureAllowedAsync(context, permission,
                        resource is null ? null : () => ValueTask.FromResult(resource), deferStepUp: true);
                }

                await ReplayAsync(context, stored!, ct);
                return;
        }

        var original = context.Response.Body;
        await using var buffer = new MemoryStream();
        context.Response.Body = buffer;
        try
        {
            await next(context);
        }
        catch
        {
            await store.ReleaseAsync(scope, key, CancellationToken.None);
            throw;
        }
        finally
        {
            context.Response.Body = original;
        }

        if (context.Response.StatusCode < StatusCodes.Status500InternalServerError)
        {
            // Preserve the result even if the client disconnected after the handler committed.
            await store.CompleteAsync(scope, key,
                new StoredResponse(context.Response.StatusCode, context.Response.ContentType, buffer.ToArray()), CancellationToken.None);
        }
        else
        {
            await store.ReleaseAsync(scope, key, CancellationToken.None);
        }

        buffer.Position = 0;
        await buffer.CopyToAsync(original, ct);
    }

    private static async Task ReplayAsync(HttpContext context, StoredResponse stored, CancellationToken ct)
    {
        context.Response.StatusCode = stored.StatusCode;
        context.Response.ContentType = stored.ContentType;
        context.Response.Headers[HeaderNames.IdempotencyReplayed] = "true";
        await context.Response.Body.WriteAsync(stored.Body, ct);
    }

    private static async Task<string> HashRequestAsync(HttpRequest request, string? tenantId, CancellationToken ct)
    {
        request.EnableBuffering();
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(Encoding.UTF8.GetBytes($"{request.Method} {request.Path}\n"));

        if (tenantId is not null)
        {
            hash.AppendData(Encoding.UTF8.GetBytes($"{tenantId}\n"));
        }

        using var body = new MemoryStream();
        await request.Body.CopyToAsync(body, ct);
        request.Body.Position = 0;
        hash.AppendData(body.ToArray());
        return Convert.ToHexString(hash.GetHashAndReset());
    }
}
