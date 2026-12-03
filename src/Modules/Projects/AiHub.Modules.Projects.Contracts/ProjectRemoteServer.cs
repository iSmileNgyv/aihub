namespace AiHub.Modules.Projects.Contracts;

public sealed record ProjectRemoteServer(string Host, int Port, string User, string HostKey, string PrivateKey);

public interface IProjectRemoteServers
{
    Task<ProjectRemoteServer?> FindAsync(string tenantId, string projectId, CancellationToken cancellationToken);
}
