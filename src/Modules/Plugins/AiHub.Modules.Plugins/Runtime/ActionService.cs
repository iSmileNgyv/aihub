using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Domain;
using AiHub.Modules.Plugins.Persistence;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Plugins.Runtime;

internal sealed record ActionInput(string? TaskId, JsonElement? Input);

internal sealed record ActionView(string InstallId, string PluginId, string Key, string Label, string? Icon, string Scope, bool Sensitive, int? GrantTtlSeconds, JsonElement? InputSchema);

/// <summary>Plugin-declared buttons: listing and invocation, with step-up 2FA for sensitive actions (and a per user/project/action grant TTL).</summary>
internal sealed class ActionService(PluginsDbContext db, PluginStore store, SettingsService settings, PluginTransport transport, PluginVault vault, ICurrentTenant tenant,
    ICurrentUser user, IAuthorizer authorizer, TimeProvider clock, PluginActors actors, ITaskActorDirectory tasks)
{
    public async Task<IReadOnlyList<ActionView>> ListAsync(string projectId, string? scope, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var active = await store.ActiveAsync(tenantId, projectId, ct);
        var project = new ResourceRef(ProjectPermissions.Resource, projectId);
        var subject = Subject.ForUser(tenantId, user.UserId);
        var canUpdate = await authorizer.CanAsync(subject, ProjectPermissions.Update, project, ct);
        var canInvoke = await authorizer.CanAsync(subject, PluginPermissions.InvokeAction, project, ct);
        return active.SelectMany(p => p.Manifest.Actions.Where(a => (scope is null || a.Scope == scope) && (canUpdate || (a.Delegable && canInvoke)))
                .Select(a => new ActionView(p.Install.Id, p.Install.PluginId, a.Key, a.Label, a.Icon, a.Scope, a.Sensitive, a.Sensitive ? a.GrantTtlSeconds : null, a.InputSchema)))
            .ToList();
    }

    public async Task<JsonElement> InvokeAsync(HttpContext http, string projectId, string installId, string actionKey, ActionInput input, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var userId = user.UserId;
        var plugin = (await store.ActiveAsync(tenantId, projectId, ct)).SingleOrDefault(x => x.Install.Id == installId)
            ?? throw Problems.NotFound("Plugin not found", "The plugin is not enabled for this project.");
        var action = plugin.Manifest.Actions.SingleOrDefault(x => x.Key == actionKey) ?? throw Problems.NotFound("Action not found");

        var subject = Subject.ForUser(tenantId, userId);
        var project = new ResourceRef(ProjectPermissions.Resource, projectId);
        var canUpdate = await authorizer.CanAsync(subject, ProjectPermissions.Update, project, ct);
        var permission = action.Delegable && !canUpdate ? PluginPermissions.InvokeAction : ProjectPermissions.Update;
        await EndpointAuthorizationExtensions.EnsureAllowedAsync(http, permission,
            () => ValueTask.FromResult<ResourceRef?>(project), deferStepUp: true);

        if (action.Sensitive)
        {
            if (!await authorizer.CanAsync(subject, PluginPermissions.SensitiveAction, null, ct))
            {
                throw Problems.Forbidden("Forbidden", $"Missing permission '{PluginPermissions.SensitiveAction}'.");
            }

            if (!await HasGrantAsync(tenantId, userId, projectId, installId, actionKey, ct))
            {
                await EndpointAuthorizationExtensions.RequireStepUpAsync(http, tenantId, userId, PluginPermissions.SensitiveAction);
                if (action.GrantTtlSeconds > 0)
                {
                    await WriteGrantAsync(tenantId, userId, projectId, installId, actionKey, action.GrantTtlSeconds, ct);
                }
            }
        }

        var isAdmin = await actors.IsAdminAsync(tenantId, userId, ct);
        JsonElement? changes = null;
        if (action.TaskChanges && !isAdmin)
        {
            if (string.IsNullOrEmpty(input.TaskId))
                throw Problems.Validation(new Dictionary<string, string[]> { ["task_id"] = ["A completed task is required."] });
            changes = await tasks.GetSubmittedChangesAsync(tenantId, projectId, input.TaskId, userId, ct);
        }

        var resolved = await settings.ResolveAsync(plugin.Install, plugin.Manifest, projectId, ct);
        var idempotencyKey = http.Request.Headers.TryGetValue("Idempotency-Key", out var key) && key.Count == 1 ? key.ToString() : "act_" + Guid.NewGuid().ToString("N");
        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            action = actionKey,
            tenant_id = tenantId,
            idempotency_key = idempotencyKey,
            project_id = projectId,
            task_id = input.TaskId,
            user_id = userId,
            actor_is_admin = isAdmin,
            changes,
            input = input.Input,
            settings = resolved.Values,
        }, PluginStore.Json);
        var headers = Calls.Headers(plugin.Manifest.Headers, resolved);
        headers["X-AiHub-Event"] = "action." + actionKey;
        headers["X-AiHub-Plugin"] = plugin.Install.PluginId;
        headers["X-AiHub-Tenant"] = tenantId;
        headers["Idempotency-Key"] = idempotencyKey;
        var url = Calls.Url(plugin.Manifest, action.Url);
        var secret = vault.UnprotectSigning(tenantId, plugin.Install.Id, plugin.Install.ProtectedSigningSecret);
        var response = transport.UrlAllowed(url)
            ? await transport.PostAsync(url, body, secret, headers, TimeSpan.FromMilliseconds(action.TimeoutMs), ct)
            : new TransportResult(0, null, "insecure_url", false, 0);
        var status = response.Ok ? "ok" : response.TimedOut ? "timeout" : "error";
        db.Audit.Add(store.NewAudit(plugin.Install, Kinds.Action, actionKey, projectId, userId, status, durationMs: response.DurationMs, idempotencyKey: headers["Idempotency-Key"],
            reason: response.Ok ? null : response.Error ?? $"HTTP {response.Status}", detail: new { sensitive = action.Sensitive, task_id = input.TaskId }));
        await db.SaveChangesAsync(ct);
        if (!response.Ok)
        {
            throw new ProblemException(StatusCodes.Status502BadGateway, "plugin_action_failed", "The plugin action failed",
                response.TimedOut ? "The plugin did not answer in time." : response.Error ?? $"The plugin answered HTTP {response.Status}.");
        }

        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(response.Body) ? "{}" : response.Body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(new { raw = response.Body });
        }
    }

    private Task<bool> HasGrantAsync(string tenantId, string userId, string projectId, string installId, string actionKey, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        return db.Grants.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.UserId == userId && x.ProjectId == projectId && x.InstallId == installId
            && x.ActionKey == actionKey && x.ExpiresAt > now, ct);
    }

    private async Task WriteGrantAsync(string tenantId, string userId, string projectId, string installId, string actionKey, int ttlSeconds, CancellationToken ct)
    {
        var expires = clock.GetUtcNow().AddSeconds(ttlSeconds);
        var row = await db.Grants.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.UserId == userId && x.ProjectId == projectId && x.InstallId == installId
            && x.ActionKey == actionKey, ct);
        if (row is null)
        {
            db.Grants.Add(new GrantRow { TenantId = tenantId, UserId = userId, ProjectId = projectId, InstallId = installId, ActionKey = actionKey, ExpiresAt = expires });
        }
        else
        {
            row.ExpiresAt = expires;
        }

        await db.SaveChangesAsync(ct);
    }
}
