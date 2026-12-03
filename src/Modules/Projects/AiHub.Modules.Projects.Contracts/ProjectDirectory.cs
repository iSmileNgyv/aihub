namespace AiHub.Modules.Projects.Contracts;

/// <summary>Where a project's code lives, as other modules (Tasks) need it to run an agent on it.</summary>
public sealed record ProjectExecutionInfo(string Id, string Name, string RunnerId, string WorktreeId, string VcsEngine, bool Ready, string? VpsId = null);

public interface IProjectDirectory
{
    Task<ProjectExecutionInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken);

    Task<bool> OwnsTaskWorktreeAsync(string tenantId, string projectId, string worktreeId, CancellationToken cancellationToken) =>
        Task.FromResult(false);

    /// <summary>Stations bound to the tenant's unarchived projects, including provisioning projects.</summary>
    Task<string[]> BoundRunnerIdsAsync(string tenantId, CancellationToken cancellationToken) =>
        Task.FromResult(Array.Empty<string>());

    /// <summary>The ready projects whose code lives on a server.</summary>
    Task<IReadOnlyList<ProjectExecutionInfo>> ListByRunnerAsync(string tenantId, string runnerId, CancellationToken cancellationToken);
}

/// <summary>Naming convention shared by runtime and runner inspection.</summary>
public static class ProjectRuntimeNames
{
    public static string ComposeProject(string projectId) => "aihub-" + projectId.ToLowerInvariant();
}
