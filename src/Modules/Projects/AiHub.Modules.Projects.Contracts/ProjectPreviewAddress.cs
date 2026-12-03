namespace AiHub.Modules.Projects.Contracts;

public interface IProjectPreviewAddress
{
    Task<string?> GetAddressAsync(string tenantId, string projectId, CancellationToken ct);
}
