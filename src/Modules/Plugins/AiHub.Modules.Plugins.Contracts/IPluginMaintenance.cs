namespace AiHub.Modules.Plugins.Contracts;

/// <summary>Administration from the trusted platform maintenance command.</summary>
public interface IPluginMaintenance
{
    Task<string> RefreshAsync(string tenantId, string installId, string actor, CancellationToken cancellationToken);

    Task SetListEntryAsync(string tenantId, string installId, string setting, string entry, string actor, CancellationToken cancellationToken);
}
