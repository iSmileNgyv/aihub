using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Runners.Crypto;
using AiHub.Modules.Runners.Features.CreateEnrollment;
using AiHub.Modules.Runners.Gateway;
using AiHub.Modules.Runners.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Runners.Features.EnrollRunner;

internal sealed class EnrollRunnerInput
{
    public string? EnrollToken { get; init; }
    public string? PublicKey { get; init; }
    public string? Kind { get; init; }
    public string? Version { get; init; }
    public string[]? Capabilities { get; init; }
    public EnrollHostInput? Host { get; init; }
}

internal sealed class EnrollHostInput
{
    public string? Os { get; init; }
    public string? Arch { get; init; }
    public string? Hostname { get; init; }
}

internal sealed record EnrollRunnerResponse(string RunnerId, string TenantId, string HubSigningKey, string ReleaseSigningKey);

/// <summary><c>POST /runner/v1/enroll</c>: anonymous; the one-time enrollment token is the credential.</summary>
internal sealed class EnrollRunnerHandler(
    RunnersDbContext db, HubKeys keys, IPrefixedIdGenerator ids, TimeProvider clock)
{
    public async Task<EnrollRunnerResponse> EnrollAsync(EnrollRunnerInput input, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.EnrollToken))
        {
            throw Invalid("enroll_token", "Enrollment token is required.");
        }

        var now = clock.GetUtcNow();
        var hash = CreateEnrollmentHandler.HashToken(input.EnrollToken);
        var token = await db.EnrollmentTokens.AsNoTracking().SingleOrDefaultAsync(x => x.TokenHash == hash, ct);
        if (token is null || token.UsedAt is not null || token.ExpiresAt <= now)
        {
            throw new ProblemException(StatusCodes.Status401Unauthorized, ProblemCodes.Unauthorized,
                "Invalid enrollment token", "The enrollment token is unknown, expired or already used.");
        }

        if (!Ed25519.IsValidPublicKey(input.PublicKey))
        {
            throw Invalid("public_key", "Public key must be a Base64 Ed25519 key (32 bytes).");
        }

        if (!string.Equals(input.Kind, token.Kind, StringComparison.Ordinal))
        {
            throw Invalid("kind", $"This token enrolls a '{token.Kind}' runner.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var consumed = await db.EnrollmentTokens.Where(x => x.Id == token.Id && x.UsedAt == null && x.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(x => x.UsedAt, now), ct);
        if (consumed == 0)
        {
            throw new ProblemException(StatusCodes.Status401Unauthorized, ProblemCodes.Unauthorized,
                "Invalid enrollment token", "The enrollment token is unknown, expired or already used.");
        }

        var id = ids.Create(RunnerRow.IdPrefix);
        db.Runners.Add(new RunnerRow
        {
            Id = id,
            TenantId = token.TenantId,
            Name = token.Name ?? input.Host?.Hostname ?? id,
            Kind = token.Kind,
            Version = input.Version ?? "unknown",
            PublicKey = input.PublicKey!,
            CapabilitiesJson = JsonSerializer.Serialize(input.Capabilities ?? []),
            HostOs = input.Host?.Os ?? "unknown",
            HostArch = input.Host?.Arch ?? "unknown",
            HostName = input.Host?.Hostname,
            CreatedAt = now,
        });
        await db.EnrollmentTokens.Where(x => x.Id == token.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.RunnerId, id), ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);

        await keys.LoadAsync(ct);
        return new EnrollRunnerResponse(id, token.TenantId, keys.HubPublicKey, keys.ReleasePublicKey);
    }

    private static ProblemException Invalid(string field, string message) =>
        Problems.Validation(new Dictionary<string, string[]> { [field] = [message] });
}
