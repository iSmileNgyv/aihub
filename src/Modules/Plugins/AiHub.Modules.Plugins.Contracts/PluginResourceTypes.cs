using System.Text.Json;

namespace AiHub.Modules.Plugins.Contracts;

public sealed record PluginResourceType(string Key, string Label);
public sealed record PluginResourceScope(string TenantId, string? ProjectId, string Id, int Version, string Type);
public sealed record PluginResourceInput(PluginResourceScope Scope, string Name, string ContentType, byte[] Bytes);
public sealed record PluginResourcePart(string Key, string Label, string? Text, string? JpegBase64, bool Query = false);
public sealed record PluginResourceIndex(string Summary, PluginResourcePart[] Parts);

public interface IPluginResourceTypes
{
    const string Prefix = "plugin:";
    Task<IReadOnlyList<PluginResourceType>> ListAsync(string tenantId, string? projectId, CancellationToken ct);
    Task<PluginResourceIndex?> ProcessAsync(PluginResourceInput input, CancellationToken ct);
    Task<PluginResourcePart?> ReadAsync(PluginResourceScope scope, string part, JsonElement query, string requestId, CancellationToken ct);
}
