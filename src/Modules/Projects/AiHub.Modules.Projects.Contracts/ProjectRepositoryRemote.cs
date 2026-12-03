namespace AiHub.Modules.Projects.Contracts;

public enum RepositoryRemoteOperation
{
    Fetch,
    Pull,
    Push,
    Rebase,
    ListReleases,
    CreateRelease,
}

public sealed record RepositoryRemoteRequest(
    RepositoryRemoteOperation Operation, string? Branch = null, string? Version = null, string? Message = null);

public sealed record RepositoryRemoteResult(string? ErrorCode = null, IReadOnlyList<string>? Releases = null);

/// <summary>Runs a project's source operation without sharing connection secrets with the caller.</summary>
public interface IProjectRepositoryRemote
{
    /// <returns>Null if the project has no managed remote and the station can use its normal repository configuration.</returns>
    Task<RepositoryRemoteResult?> RunAsync(string tenantId, string projectId, RepositoryRemoteRequest request, CancellationToken ct);
}
