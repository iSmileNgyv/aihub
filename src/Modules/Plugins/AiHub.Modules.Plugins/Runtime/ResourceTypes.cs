using System.Text.Json;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Domain;
using AiHub.Modules.Plugins.Persistence;

namespace AiHub.Modules.Plugins.Runtime;

internal sealed class ResourceTypes(PluginStore store, SettingsService settings, PluginTransport transport, PluginVault vault,
    PluginsDbContext db) : IPluginResourceTypes
{
    public async Task<IReadOnlyList<PluginResourceType>> ListAsync(string tenantId, string? projectId, CancellationToken ct) =>
        [.. (await store.ActiveAsync(tenantId, projectId, ct))
            .SelectMany(plugin => plugin.Manifest.ResourceTypes.Select(type => new PluginResourceType(Key(plugin, type), type.Label)))];

    public Task<PluginResourceIndex?> ProcessAsync(PluginResourceInput input, CancellationToken ct) =>
        CallAsync<PluginResourceIndex>(input.Scope, null, null, input, $"{input.Scope.Id}:{input.Scope.Version}", ct);

    public Task<PluginResourcePart?> ReadAsync(PluginResourceScope scope, string part, JsonElement query, string requestId, CancellationToken ct) =>
        CallAsync<PluginResourcePart>(scope, part, query, null, requestId, ct);

    private async Task<T?> CallAsync<T>(PluginResourceScope scope, string? part, JsonElement? query, PluginResourceInput? input,
        string requestId, CancellationToken ct) where T : class
    {
        var plugins = await store.ActiveAsync(scope.TenantId, scope.ProjectId, ct);
        foreach (var plugin in plugins)
        {
            var type = plugin.Manifest.ResourceTypes.FirstOrDefault(type => Key(plugin, type) == scope.Type);
            var path = input is null ? type?.ReadUrl : type?.ProcessUrl;
            if (path is null)
                continue;

            var resolved = await settings.ResolveAsync(plugin.Install, plugin.Manifest, scope.ProjectId, ct);
            var evt = input is null ? "resource.read" : "resource.process";
            var headers = Calls.Headers(plugin.Manifest.Headers, resolved);
            headers["X-AiHub-Event"] = evt;
            headers["X-AiHub-Plugin"] = plugin.Install.PluginId;
            headers["X-AiHub-Tenant"] = scope.TenantId;
            headers["Idempotency-Key"] = requestId;
            var body = JsonSerializer.SerializeToUtf8Bytes(new
            {
                scope.TenantId, scope.ProjectId, scope.Id, scope.Version, scope.Type, name = input?.Name,
                content_type = input?.ContentType, content_base64 = input?.Bytes,
                part, query, settings = resolved.Values,
            }, PluginStore.Json);
            var url = Calls.Url(plugin.Manifest, path);
            var secret = vault.UnprotectSigning(plugin.Install.TenantId, plugin.Install.Id, plugin.Install.ProtectedSigningSecret);
            var response = transport.UrlAllowed(url)
                ? await transport.PostAsync(url, body, secret, headers, TimeSpan.FromSeconds(90), ct)
                : new TransportResult(0, null, "insecure_url", false, 0);
            db.Audit.Add(store.NewAudit(plugin.Install, Kinds.Action, evt, scope.ProjectId,
                status: response.Ok ? "ok" : "error", durationMs: response.DurationMs, idempotencyKey: requestId));
            await db.SaveChangesAsync(ct);
            if (!response.Ok || response.Body is null)
                return null;

            return JsonSerializer.Deserialize<T>(response.Body, PluginStore.Json);
        }

        return null;
    }

    private static string Key(ActivePlugin plugin, ResourceTypeDef type) =>
        IPluginResourceTypes.Prefix + plugin.Manifest.Id + ":" + type.Key;
}
