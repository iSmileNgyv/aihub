using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace Iso.Access;

public sealed class StepUpOverride
{
    public required string Scope { get; init; }
    public required string Operation { get; init; }
    public bool Required { get; set; }
}

public sealed class StepUpChallenge
{
    public required string Id { get; init; }
    public required string Fingerprint { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }
}

public static class AccessMapping
{
    public static void MapStepUp(this ModelBuilder model)
    {
        var policy = model.Entity<StepUpOverride>().ToTable("access_step_up");
        policy.HasKey(row => new { row.Scope, row.Operation });
        policy.Property(row => row.Scope).HasColumnName("scope").HasMaxLength(128);
        policy.Property(row => row.Operation).HasColumnName("operation").HasMaxLength(128);
        policy.Property(row => row.Required).HasColumnName("requires_step_up");

        var challenge = model.Entity<StepUpChallenge>().ToTable("access_step_up_challenges");
        challenge.HasKey(row => row.Id);
        challenge.Property(row => row.Id).HasColumnName("id").HasMaxLength(64);
        challenge.Property(row => row.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64);
        challenge.Property(row => row.ExpiresAt).HasColumnName("expires_at");
        challenge.HasIndex(row => row.ExpiresAt);
    }
}

public sealed class EfStepUpChallenges(DbContext db) : IStepUpChallenges
{
    public async Task IssueAsync(string challenge, string fingerprint, DateTimeOffset now, DateTimeOffset expires,
        CancellationToken ct)
    {
        var rows = db.Set<StepUpChallenge>();
        await rows.Where(row => row.ExpiresAt <= now).ExecuteDeleteAsync(ct);
        rows.Add(new StepUpChallenge { Id = Digest(challenge), Fingerprint = fingerprint, ExpiresAt = expires });
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> ConsumeAsync(string challenge, string fingerprint, DateTimeOffset now, CancellationToken ct)
    {
        var digest = Digest(challenge);
        return await db.Set<StepUpChallenge>()
            .Where(row => row.Id == digest && row.Fingerprint == fingerprint && row.ExpiresAt > now)
            .ExecuteDeleteAsync(ct) == 1;
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
