namespace AiHub.Modules.Projects.Contracts;

/// <summary>One app of a project that can be deployed. <paramref name="Port"/> is the port the app listens on inside its container.</summary>
public sealed record DeployApp(string Name, string Path, string? StackId, int? Port, bool Preview, IReadOnlyDictionary<string, string>? Runtime);

/// <summary>Where a project's code lives and which apps it has, as the Deploy module needs them.</summary>
public sealed record ProjectDeployInfo(
    string Id, string Name, string RunnerId, string WorktreeId, string VcsEngine, string? DefaultBranch, int PreviewPort, IReadOnlyList<DeployApp> Apps);

public interface IProjectDeployInfo
{
    Task<ProjectDeployInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken);
}
