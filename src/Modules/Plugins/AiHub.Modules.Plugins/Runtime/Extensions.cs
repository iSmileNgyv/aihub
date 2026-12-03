using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Plugins.Contracts;

namespace AiHub.Modules.Plugins.Runtime;

/// <summary>What enabled plugins add to a project's agent runs: prompt text and MCP servers.</summary>
internal sealed class AgentExtensions(PluginStore store, SettingsService settings, PluginVault vault, PluginActors actors) : IPluginAgentExtensions
{
    public Task<PluginAgentExtensions> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        BuildAsync(tenantId, projectId, null, cancellationToken);

    public Task<PluginAgentExtensions> GetAsync(string tenantId, string projectId, PluginRunScope scope, CancellationToken cancellationToken) =>
        BuildAsync(tenantId, projectId, scope, cancellationToken);

    private async Task<PluginAgentExtensions> BuildAsync(string tenantId, string projectId, PluginRunScope? scope, CancellationToken cancellationToken)
    {
        var text = new StringBuilder();
        var servers = new List<PluginMcpServer>();
        foreach (var plugin in await store.ActiveAsync(tenantId, projectId, cancellationToken))
        {
            foreach (var instruction in plugin.Manifest.Instructions)
            {
                text.Append("## ").Append(plugin.Manifest.Name).Append(" - ").Append(instruction.Key).Append("\n\n").Append(instruction.Text.Trim()).Append("\n\n");
            }

            if (plugin.Manifest.McpServers.Count == 0)
            {
                continue;
            }

            var resolved = await settings.ResolveAsync(plugin.Install, plugin.Manifest, projectId, cancellationToken);
            foreach (var server in plugin.Manifest.McpServers)
            {
                var headers = Calls.Headers(server.Headers, resolved);
                if (server.RunContext)
                {
                    if (scope is null)
                    {
                        continue;
                    }

                    var body = JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        tenant_id = tenantId, project_id = projectId, task_id = scope.TaskId, user_id = scope.UserId,
                        actor_is_admin = await actors.IsAdminAsync(tenantId, scope.UserId, cancellationToken),
                        plugin_id = plugin.Install.PluginId, server_key = server.Key, expires_at = scope.ExpiresAt.ToUnixTimeSeconds(), mode = scope.Mode,
                        settings = resolved.Values, secrets = resolved.Secrets,
                    }, PluginStore.Json);
                    var secret = vault.UnprotectSigning(tenantId, plugin.Install.Id, plugin.Install.ProtectedSigningSecret);
                    headers["X-AiHub-Run"] = SealRun(body, secret);
                }

                servers.Add(new PluginMcpServer(plugin.Install.PluginId, server.Key, server.Url, server.Tools, headers));
            }
        }

        return text.Length == 0 && servers.Count == 0 ? PluginAgentExtensions.None : new PluginAgentExtensions(text.ToString().TrimEnd(), servers);
    }

    private static string SealRun(byte[] body, string secret)
    {
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        using var cipher = new AesGcm(key, 16);
        var packed = new byte[12 + body.Length + 16];
        RandomNumberGenerator.Fill(packed.AsSpan(0, 12));
        cipher.Encrypt(packed.AsSpan(0, 12), body, packed.AsSpan(12, body.Length), packed.AsSpan(12 + body.Length), "aihub-plugin-run-v1"u8);
        return Convert.ToBase64String(packed).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}

/// <summary>Deploy target types registered by plugins; the Deploy module hands such deployments over.</summary>
internal sealed class DeployTargets(PluginStore store, SettingsService settings, PluginTransport transport, PluginVault vault, Persistence.PluginsDbContext db,
    PluginActors actors, ITaskActorDirectory tasks) : IPluginDeployTargets
{
    public async Task<IReadOnlyList<PluginDeployTargetInfo>> ListAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        (await store.ActiveAsync(tenantId, projectId, cancellationToken))
        .SelectMany(p => p.Manifest.DeployTargets.Select(t => new PluginDeployTargetInfo(t.Type, t.Label, p.Install.PluginId))).ToList();

    public async Task<PluginDeployResult?> DeployAsync(PluginDeployRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var type = request.Target.StartsWith(IPluginDeployTargets.Prefix, StringComparison.Ordinal) ? request.Target[IPluginDeployTargets.Prefix.Length..] : request.Target;
        var plugin = (await store.ActiveAsync(request.TenantId, request.ProjectId, cancellationToken)).FirstOrDefault(p => p.Manifest.DeployTargets.Any(t => t.Type == type));
        if (plugin is null)
        {
            return null;
        }

        var target = plugin.Manifest.DeployTargets.First(t => t.Type == type);
        var resolved = await settings.ResolveAsync(plugin.Install, plugin.Manifest, request.ProjectId, cancellationToken);
        var userId = string.IsNullOrEmpty(request.UserId) ? null : request.UserId;
        var isAdmin = await actors.IsAdminAsync(request.TenantId, userId, cancellationToken);
        object? changes = null;
        if (!isAdmin && userId is not null && !string.IsNullOrEmpty(request.TaskId))
        {
            changes = await tasks.GetSubmittedChangesAsync(request.TenantId, request.ProjectId, request.TaskId, userId, cancellationToken);
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            type,
            user_id = userId,
            actor_is_admin = isAdmin,
            task_id = request.TaskId,
            changes,
            input = request.Input,
            tenant_id = request.TenantId,
            project_id = request.ProjectId,
            deployment_id = request.DeploymentId,
            environment_id = request.EnvironmentId,
            environment_kind = request.EnvironmentKind,
            ref_type = request.RefType,
            ref_name = request.RefName,
            commit = request.Commit,
            rollback = request.Rollback,
            settings = resolved.Values,
        }, PluginStore.Json);
        var headers = Calls.Headers(plugin.Manifest.Headers, resolved);
        headers["X-AiHub-Event"] = "deploy.target." + type;
        headers["X-AiHub-Plugin"] = plugin.Install.PluginId;
        headers["X-AiHub-Tenant"] = request.TenantId;
        headers["Idempotency-Key"] = request.DeploymentId;
        var url = Calls.Url(plugin.Manifest, target.Url);
        var secret = vault.UnprotectSigning(plugin.Install.TenantId, plugin.Install.Id, plugin.Install.ProtectedSigningSecret);
        var response = transport.UrlAllowed(url)
            ? await transport.PostAsync(url, body, secret, headers, TimeSpan.FromMilliseconds(target.TimeoutMs), cancellationToken)
            : new TransportResult(0, null, "insecure_url", false, 0);
        db.Audit.Add(store.NewAudit(plugin.Install, Kinds.Action, "deploy." + type, request.ProjectId, status: response.Ok ? "ok" : response.TimedOut ? "timeout" : "error",
            durationMs: response.DurationMs, idempotencyKey: request.DeploymentId, reason: response.Ok ? null : response.Error ?? $"HTTP {response.Status}"));
        await db.SaveChangesAsync(cancellationToken);
        if (!response.Ok)
        {
            return new PluginDeployResult(false, null, response.TimedOut ? "The deploy target did not answer in time." : response.Error ?? $"The deploy target answered HTTP {response.Status}.", []);
        }

        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(response.Body) ? "{}" : response.Body);
            var root = document.RootElement;
            var succeeded = !root.TryGetProperty("succeeded", out var s) || s.ValueKind != JsonValueKind.False;
            var log = root.TryGetProperty("log", out var l) && l.ValueKind == JsonValueKind.Array
                ? l.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];
            return new PluginDeployResult(succeeded, root.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null,
                succeeded ? null : root.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : "The deploy target reported a failure.", log);
        }
        catch (JsonException)
        {
            return new PluginDeployResult(false, null, "The deploy target answered with invalid JSON.", []);
        }
    }
}
