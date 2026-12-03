namespace AiHub.Modules.Tenancy.Contracts;

/// <summary>Lists distinct user identities with active workspace membership for platform administration.</summary>
public interface IPlatformMemberDirectory
{
    Task<IReadOnlyList<PlatformMember>> ListAsync(string? search, int offset, int limit, CancellationToken cancellationToken);
}

public sealed record PlatformMember(string UserId, string? Name, string? Email);
