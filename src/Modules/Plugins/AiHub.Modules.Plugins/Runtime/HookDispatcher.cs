using System.Text.Json;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Domain;
using AiHub.Modules.Plugins.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Plugins.Runtime;

internal static class Calls
{
    public static string Url(PluginManifest manifest, string relative) => manifest.BaseUrl!.TrimEnd('/') + relative;

    /// <summary>Endpoint headers with {settings.x} / {secrets.x} placeholders filled in.</summary>
    public static Dictionary<string, string> Headers(IReadOnlyDictionary<string, string> templates, ResolvedSettings settings)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, template) in templates)
        {
            var value = template;
            foreach (var (key, setting) in settings.Values)
            {
                value = value.Replace("{settings." + key + "}", setting.ValueKind == JsonValueKind.String ? setting.GetString() : setting.GetRawText(), StringComparison.Ordinal);
            }

            foreach (var (key, secret) in settings.Secrets)
            {
                value = value.Replace("{secrets." + key + "}", secret, StringComparison.Ordinal);
            }

            result[name] = value;
        }

        return result;
    }
}

/// <summary>Delivers hooks to the plugins that are enabled for the tenant/project: signed HTTP, per-hook timeout, retries and audit.</summary>
internal sealed class HookDispatcher(PluginStore store, SettingsService settings, PluginsDbContext db, PluginTransport transport, PluginVault vault,
    IOptions<PluginOptions> options, TimeProvider clock, PluginActors actors) : IPluginHooks
{
    public async Task<HookOutcome> DispatchAsync(HookRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var key = request.IdempotencyKey ?? $"{request.Event}:{Guid.NewGuid():N}";
        var path = request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        var results = new List<HookPluginResult>();
        HookOutcome? decided = null;

        foreach (var plugin in await store.ActiveAsync(request.TenantId, request.ProjectId, cancellationToken))
        {
            foreach (var hook in plugin.Manifest.Hooks.Where(h => h.Event == request.Event && (path is null || h.Paths.Count == 0 || h.Paths.Any(g => Glob.Matches(g, path)))))
            {
                var result = await DeliverAsync(plugin, hook, request, key, cancellationToken);
                results.Add(result);
                if (result.Decision != HookDecision.Allow && (decided is null || result.Decision > decided.Decision))
                {
                    decided = new HookOutcome(result.Decision, result.Reason, result.PluginId, results);
                }
            }

            if (decided is { Decision: HookDecision.Deny })
            {
                break;
            }
        }

        return decided is null ? new HookOutcome(HookDecision.Allow, null, null, results) : decided with { Results = results };
    }

    private async Task<HookPluginResult> DeliverAsync(ActivePlugin plugin, HookDef hook, HookRequest request, string key, CancellationToken ct)
    {
        var gate = HookEvents.IsGate(hook.Event);
        if (!gate && request.IdempotencyKey is not null
            && await db.Audit.AsNoTracking().AnyAsync(x => x.InstallId == plugin.Install.Id && x.Action == request.Event && x.IdempotencyKey == key && x.Status == "ok", ct))
        {
            // The same notification already reached this plugin (e.g. a task emitted by Tasks and by WorkItems).
            return new HookPluginResult(plugin.Install.PluginId, HookDecision.Allow, null, "duplicate");
        }

        var resolved = await settings.ResolveAsync(plugin.Install, plugin.Manifest, request.ProjectId, ct);
        var envelope = new
        {
            id = "hk_" + Guid.NewGuid().ToString("N"),
            @event = request.Event,
            tenant_id = request.TenantId,
            project_id = request.ProjectId,
            user_id = request.UserId,
            actor_is_admin = await actors.IsAdminAsync(request.TenantId, request.UserId, ct),
            occurred_at = clock.GetUtcNow(),
            idempotency_key = key,
            settings = resolved.Values,
            data = request.Data,
        };
        var body = JsonSerializer.SerializeToUtf8Bytes(envelope, PluginStore.Json);
        var url = Calls.Url(plugin.Manifest, hook.Url);
        var secret = vault.UnprotectSigning(plugin.Install.TenantId, plugin.Install.Id, plugin.Install.ProtectedSigningSecret);
        var headers = Calls.Headers(plugin.Manifest.Headers, resolved);
        headers["X-AiHub-Event"] = request.Event;
        headers["X-AiHub-Plugin"] = plugin.Install.PluginId;
        headers["X-AiHub-Tenant"] = request.TenantId;
        headers["Idempotency-Key"] = key;

        var decision = HookDecision.Allow;
        var applyPreview = false;
        var restrictWorkspace = false;
        string? reason = null;
        var status = "ok";
        for (var attempt = 1; attempt <= hook.Retries + 1; attempt++)
        {
            headers["X-AiHub-Attempt"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var response = transport.UrlAllowed(url)
                ? await transport.PostAsync(url, body, secret, headers, TimeSpan.FromMilliseconds(hook.TimeoutMs), ct)
                : new TransportResult(0, null, "insecure_url", false, 0);
            (decision, reason, status) = Interpret(hook, gate, response);
            applyPreview = status == "ok" && decision == HookDecision.Allow &&
                request.Event == HookEvents.FileAfterWrite && request.Data.ValueKind == JsonValueKind.Object && request.Data.TryGetProperty("preview", out var preview) &&
                preview.ValueKind == JsonValueKind.True && ResponseFlag(response.Body, "apply_preview");
            restrictWorkspace = status == "ok" && decision == HookDecision.Allow
                && request.Event == HookEvents.AgentRunBefore && ResponseFlag(response.Body, "restrict_workspace");
            db.Audit.Add(store.NewAudit(plugin.Install, Kinds.Hook, request.Event, request.ProjectId, request.UserId, status: status, decision: decision.ToString().ToLowerInvariant(),
                reason: reason, attempt: attempt, durationMs: response.DurationMs, idempotencyKey: key));
            if (!response.Retryable || attempt > hook.Retries)
            {
                break;
            }

            await Task.Delay(options.Value.RetryDelayMs * attempt, ct);
        }

        await db.SaveChangesAsync(ct);
        return new HookPluginResult(plugin.Install.PluginId, decision, reason, status, applyPreview, restrictWorkspace);
    }

    private static bool ResponseFlag(string? body, string name)
    {
        if (string.IsNullOrEmpty(body))
            return false;

        try
        {
            using var json = JsonDocument.Parse(body);
            return json.RootElement.ValueKind == JsonValueKind.Object &&
                json.RootElement.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static (HookDecision Decision, string? Reason, string Status) Interpret(HookDef hook, bool gate, TransportResult response)
    {
        if (response.Ok)
        {
            if (!gate)
            {
                return (HookDecision.Allow, null, "ok");
            }

            try
            {
                using var document = JsonDocument.Parse(response.Body ?? string.Empty);
                var verdict = document.RootElement.TryGetProperty("decision", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
                var reason = document.RootElement.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                var after = hook.Event == HookEvents.FileAfterWrite;
                switch (verdict)
                {
                    case "allow":
                        return (HookDecision.Allow, reason, "ok");
                    case "deny":
                        return (after ? HookDecision.Revert : HookDecision.Deny, reason ?? "Denied by plugin.", after ? "reverted" : "denied");
                    case "revert":
                        return (after ? HookDecision.Revert : HookDecision.Deny, reason ?? "Reverted by plugin.", after ? "reverted" : "denied");
                }
            }
            catch (JsonException)
            {
                // Falls through to the failure path: an unreadable answer counts as a plugin fault.
            }

            return Failure(hook, gate, "error", "The plugin answered without a valid decision.");
        }

        var fault = response.TimedOut ? "timeout" : "error";
        var message = response.TimedOut ? $"The plugin did not answer within {hook.TimeoutMs} ms." : response.Error ?? $"The plugin answered HTTP {response.Status}.";
        return Failure(hook, gate, fault, message);
    }

    private static (HookDecision, string?, string) Failure(HookDef hook, bool gate, string status, string message)
    {
        if (!gate || !hook.FailClosed)
        {
            return (HookDecision.Allow, message, status);
        }

        return (hook.Event == HookEvents.FileAfterWrite ? HookDecision.Revert : HookDecision.Deny, "plugin_unavailable: " + message, status);
    }
}
