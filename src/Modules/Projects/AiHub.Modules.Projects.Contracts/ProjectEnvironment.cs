namespace AiHub.Modules.Projects.Contracts;

/// <summary>What other modules (Tasks) may know about a project's variables: names for everyone, values only where a rule allows.</summary>
public interface IProjectEnvironment
{
    /// <summary>Names of the project's development variables; the agent sees these and never the values.</summary>
    Task<IReadOnlyList<string>> NamesAsync(string tenantId, string projectId, CancellationToken cancellationToken);

    /// <summary>Development variables the project owner explicitly allowed the agent process to receive (default: none).</summary>
    Task<IReadOnlyDictionary<string, string>> AgentValuesAsync(string tenantId, string projectId, CancellationToken cancellationToken);

    /// <summary>Names of the variables defined for a named environment (<c>development</c>, <c>staging</c>, <c>production</c>).</summary>
    Task<IReadOnlyList<string>> NamesAsync(string tenantId, string projectId, string environment, CancellationToken cancellationToken);

    /// <summary>The decrypted variables of an environment, for the deploy pipeline only (they travel to the station as a job secret).</summary>
    Task<IReadOnlyDictionary<string, string>> ValuesAsync(string tenantId, string projectId, string environment, CancellationToken cancellationToken);
}
