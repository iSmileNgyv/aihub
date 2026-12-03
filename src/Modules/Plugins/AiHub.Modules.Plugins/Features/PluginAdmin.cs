using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Domain;
using AiHub.Modules.Plugins.Persistence;
using AiHub.Modules.Plugins.Runtime;
using AiHub.Modules.Projects.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Plugins.Features;

internal sealed record PluginView(string Id, string PluginId, string Name, string Version, string Publisher, bool Enabled, string ManifestUrl,
    IReadOnlyList<string> Hooks, bool HasActions, bool HasSettings, DateTimeOffset InstalledAt)
{
    public static PluginView From(InstallRow row, PluginManifest manifest) => new(row.Id, row.PluginId, row.Name, row.Version, row.Publisher, row.Enabled, row.ManifestUrl,
        manifest.Hooks.Select(h => h.Event).Distinct().ToList(), manifest.Actions.Count > 0, SettingsSchema.Properties(manifest.SettingsSchema).Count > 0, row.CreatedAt);
}

internal sealed record PluginInstalledView(string Id, string PluginId, string Name, string Version, string Publisher, bool Enabled, string ManifestUrl,
    IReadOnlyList<string> Hooks, bool HasActions, bool HasSettings, DateTimeOffset InstalledAt, string SigningSecret);

internal sealed record PluginDetailView(string Id, string PluginId, string Name, string Version, string Publisher, bool Enabled, string ManifestUrl,
    IReadOnlyList<string> Hooks, bool HasActions, bool HasSettings, DateTimeOffset InstalledAt, JsonElement Manifest);

internal sealed record ProjectPluginView(string InstallId, string PluginId, string Name, bool TenantEnabled, bool Enabled);

internal sealed record SettingsResponse(JsonElement? Schema, Dictionary<string, JsonElement> Values, Dictionary<string, JsonElement> Effective, List<string> SecretsSet,
    List<string> EditableKeys);

internal sealed record AuditView(string Id, string Kind, string Action, string? ProjectId, string? Actor, string? Status, string? Decision, string? Reason, int? Attempt,
    int? DurationMs, string? IdempotencyKey, JsonElement? Detail, DateTimeOffset CreatedAt);

/// <summary>Install, enable, configure and audit plugins (tenant and project level).</summary>
internal sealed class PluginAdmin(PluginsDbContext db, PluginStore store, SettingsService settings, PluginTransport transport, PluginVault vault, ICurrentTenant tenant,
    ICurrentUser user, IProjectDeployInfo projects, IPrefixedIdGenerator ids, TimeProvider clock) : IPluginMaintenance
{
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(10);

    public async Task<IReadOnlyList<PluginView>> ListAsync(CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var rows = await db.Installs.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        return rows.Select(x => PluginStore.ParseStored(x) is { } m ? PluginView.From(x, m) : null).OfType<PluginView>().ToList();
    }

    public async Task<PluginDetailView> GetAsync(string installId, CancellationToken ct)
    {
        var (install, manifest) = await LoadAsync(installId, ct);
        var view = PluginView.From(install, manifest);
        using var document = JsonDocument.Parse(install.ManifestJson);
        return new PluginDetailView(view.Id, view.PluginId, view.Name, view.Version, view.Publisher, view.Enabled, view.ManifestUrl, view.Hooks, view.HasActions, view.HasSettings,
            view.InstalledAt, document.RootElement.Clone());
    }

    public async Task<PluginInstalledView> InstallAsync(string? manifestUrl, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var (json, manifest) = await FetchAsync(manifestUrl, ct);
        if (await db.Installs.AnyAsync(x => x.TenantId == tenantId && x.PluginId == manifest.Id, ct))
        {
            throw Problems.Conflict("plugin_already_installed", "This plugin is already installed", "Use refresh to update it.");
        }

        var id = ids.Create("plg");
        var secret = PluginVault.NewSigningSecret();
        var now = clock.GetUtcNow();
        var row = new InstallRow
        {
            Id = id, TenantId = tenantId, PluginId = manifest.Id, Name = manifest.Name, Version = manifest.Version, Publisher = manifest.Publisher,
            ManifestUrl = manifestUrl!, ManifestJson = json, Enabled = false, ProtectedSigningSecret = vault.ProtectSigning(tenantId, id, secret),
            InstalledBy = user.UserId, CreatedAt = now, UpdatedAt = now,
        };
        db.Installs.Add(row);
        store.Audit(row, Kinds.Admin, "installed", actor: user.UserId, detail: new { version = manifest.Version, manifest_url = manifestUrl });
        await db.SaveChangesAsync(ct);
        var view = PluginView.From(row, manifest);
        return new PluginInstalledView(view.Id, view.PluginId, view.Name, view.Version, view.Publisher, view.Enabled, view.ManifestUrl, view.Hooks, view.HasActions,
            view.HasSettings, view.InstalledAt, secret);
    }

    public async Task<PluginView> RefreshAsync(string installId, CancellationToken ct)
    {
        var (install, _) = await LoadTrackedAsync(installId, ct);
        return await RefreshAsync(install, user.UserId, ct);
    }

    async Task<string> IPluginMaintenance.RefreshAsync(string tenantId, string installId, string actor, CancellationToken ct) =>
        (await RefreshAsync(await LoadForMaintenanceAsync(tenantId, installId, ct), actor, ct)).Version;

    async Task IPluginMaintenance.SetListEntryAsync(string tenantId, string installId, string setting, string entry, string actor, CancellationToken ct)
    {
        var install = await LoadForMaintenanceAsync(tenantId, installId, ct);
        var manifest = PluginStore.ParseStored(install) ?? throw new InvalidOperationException("Invalid installed manifest.");
        var properties = SettingsSchema.Properties(manifest.SettingsSchema);
        if (!properties.TryGetValue(setting, out var property) || SettingsSchema.IsSecret(property)
            || !property.TryGetProperty("type", out var type) || type.GetString() != "array")
            throw new ArgumentException("The setting must be a declared non-secret list.", nameof(setting));

        var separator = entry.IndexOf('=', StringComparison.Ordinal);
        if (separator < 1 || separator == entry.Length - 1)
            throw new ArgumentException("Provide a list entry in key=value format.", nameof(entry));

        var view = await settings.ViewAsync(install, manifest, null, ct);
        var prefix = entry[..(separator + 1)];
        var existing = view.Effective.TryGetValue(setting, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(value => value.GetString()!).Where(value => !value.StartsWith(prefix, StringComparison.Ordinal)).ToList()
            : [];
        existing.Add(entry);
        view.Values[setting] = JsonSerializer.SerializeToElement(existing);
        await settings.PutAsync(install, manifest, null, view.Values, actor, ct);
    }

    private async Task<InstallRow> LoadForMaintenanceAsync(string tenantId, string installId, CancellationToken ct) =>
        await db.Installs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == installId, ct)
        ?? throw Problems.NotFound("plugin_not_found", "Plugin not found.");

    private async Task<PluginView> RefreshAsync(InstallRow install, string actor, CancellationToken ct)
    {
        var (json, manifest) = await FetchAsync(install.ManifestUrl, ct);
        if (manifest.Id != install.PluginId)
        {
            throw Problems.Conflict("plugin_id_changed", "The manifest describes a different plugin", "The id of an installed plugin cannot change.");
        }

        var from = install.Version;
        install.Name = manifest.Name;
        install.Version = manifest.Version;
        install.Publisher = manifest.Publisher;
        install.ManifestJson = json;
        install.UpdatedAt = clock.GetUtcNow();
        store.Audit(install, Kinds.Admin, "refreshed", actor: actor, detail: new { from, to = manifest.Version });
        await db.SaveChangesAsync(ct);
        return PluginView.From(install, manifest);
    }

    public async Task<PluginView> SetEnabledAsync(string installId, bool enabled, CancellationToken ct)
    {
        var (install, manifest) = await LoadTrackedAsync(installId, ct);
        if (enabled)
        {
            var current = await settings.ResolveAsync(install, manifest, null, ct);
            var present = current.Values.Keys.Concat(current.Secrets.Keys).ToHashSet(StringComparer.Ordinal);
            var missing = SettingsSchema.Validate(manifest.SettingsSchema, new Dictionary<string, JsonElement>(), requireRequired: true, present);
            if (missing.Count > 0)
            {
                throw Problems.Validation(missing);
            }
        }

        install.Enabled = enabled;
        install.UpdatedAt = clock.GetUtcNow();
        store.Audit(install, Kinds.Admin, enabled ? "enabled" : "disabled", actor: user.UserId);
        await db.SaveChangesAsync(ct);
        return PluginView.From(install, manifest);
    }

    public async Task DeleteAsync(string installId, CancellationToken ct)
    {
        var (install, _) = await LoadTrackedAsync(installId, ct);
        db.Installs.Remove(install);
        db.ProjectEnables.RemoveRange(db.ProjectEnables.Where(x => x.InstallId == installId));
        db.Settings.RemoveRange(db.Settings.Where(x => x.InstallId == installId));
        db.Grants.RemoveRange(db.Grants.Where(x => x.InstallId == installId));
        store.Audit(install, Kinds.Admin, "uninstalled", actor: user.UserId);
        await db.SaveChangesAsync(ct);
    }

    public async Task<string> RotateSecretAsync(string installId, CancellationToken ct)
    {
        var (install, _) = await LoadTrackedAsync(installId, ct);
        var secret = PluginVault.NewSigningSecret();
        install.ProtectedSigningSecret = vault.ProtectSigning(install.TenantId, install.Id, secret);
        install.UpdatedAt = clock.GetUtcNow();
        store.Audit(install, Kinds.Admin, "signing_secret_rotated", actor: user.UserId);
        await db.SaveChangesAsync(ct);
        return secret;
    }

    public async Task<SettingsResponse> GetSettingsAsync(string installId, string? projectId, CancellationToken ct)
    {
        var (install, manifest) = await LoadAsync(installId, ct);
        if (projectId is not null)
        {
            await ProjectAsync(projectId, ct);
        }

        var view = await settings.ViewAsync(install, manifest, projectId, ct);
        return new SettingsResponse(view.Schema, view.Values, view.Effective, view.SecretsSet, view.EditableKeys);
    }

    public async Task<SettingsResponse> PutSettingsAsync(string installId, string? projectId, Dictionary<string, JsonElement>? values, CancellationToken ct)
    {
        var (install, manifest) = await LoadTrackedAsync(installId, ct);
        if (projectId is not null)
        {
            await ProjectAsync(projectId, ct);
        }

        await settings.PutAsync(install, manifest, projectId, values ?? [], user.UserId, ct);
        return await GetSettingsAsync(installId, projectId, ct);
    }

    public async Task<IReadOnlyList<ProjectPluginView>> ListForProjectAsync(string projectId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        await ProjectAsync(projectId, ct);
        var installs = await db.Installs.AsNoTracking().Where(x => x.TenantId == tenantId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var enabled = await db.ProjectEnables.AsNoTracking().Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Enabled).Select(x => x.InstallId).ToListAsync(ct);
        return installs.Select(x => new ProjectPluginView(x.Id, x.PluginId, x.Name, x.Enabled, enabled.Contains(x.Id))).ToList();
    }

    public async Task<ProjectPluginView> SetProjectEnabledAsync(string projectId, string installId, bool enabled, CancellationToken ct)
    {
        var (install, _) = await LoadTrackedAsync(installId, ct);
        await ProjectAsync(projectId, ct);
        if (enabled && !install.Enabled)
        {
            throw Problems.Conflict("plugin_disabled", "The plugin is not enabled for the tenant", "Ask an admin to enable it first.");
        }

        var row = await db.ProjectEnables.SingleOrDefaultAsync(x => x.InstallId == installId && x.ProjectId == projectId, ct);
        if (row is null)
        {
            db.ProjectEnables.Add(new ProjectEnableRow { InstallId = installId, ProjectId = projectId, TenantId = install.TenantId, Enabled = enabled, UpdatedBy = user.UserId, UpdatedAt = clock.GetUtcNow() });
        }
        else
        {
            row.Enabled = enabled;
            row.UpdatedBy = user.UserId;
            row.UpdatedAt = clock.GetUtcNow();
        }

        store.Audit(install, Kinds.Admin, enabled ? "project_enabled" : "project_disabled", projectId, user.UserId);
        await db.SaveChangesAsync(ct);
        return new ProjectPluginView(install.Id, install.PluginId, install.Name, install.Enabled, enabled);
    }

    public async Task<IReadOnlyList<AuditView>> AuditAsync(string installId, string? kind, int? limit, CancellationToken ct)
    {
        var (install, _) = await LoadAsync(installId, ct);
        var query = db.Audit.AsNoTracking().Where(x => x.TenantId == install.TenantId && x.InstallId == installId);
        if (!string.IsNullOrEmpty(kind))
        {
            query = query.Where(x => x.Kind == kind);
        }

        var rows = await query.OrderByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id).Take(Math.Clamp(limit ?? 50, 1, 200)).ToListAsync(ct);
        return rows.Select(x => new AuditView(x.Id, x.Kind, x.Action, x.ProjectId, x.Actor, x.Status, x.Decision, x.Reason, x.Attempt, x.DurationMs, x.IdempotencyKey,
            x.DetailJson is null ? null : JsonDocument.Parse(x.DetailJson).RootElement.Clone(), x.CreatedAt)).ToList();
    }

    private async Task ProjectAsync(string projectId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        _ = await projects.GetAsync(tenantId, projectId, ct) ?? throw Problems.NotFound("Project not found");
    }

    private async Task<(string Json, PluginManifest Manifest)> FetchAsync(string? manifestUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(manifestUrl) || !ManifestParser.IsHttpUrl(manifestUrl) || !transport.UrlAllowed(manifestUrl))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["manifest_url"] = ["Use an https URL of the plugin manifest."] });
        }

        var response = await transport.GetAsync(manifestUrl, FetchTimeout, ct);
        if (!response.Ok || response.Body is null)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["manifest_url"] = [$"The manifest could not be fetched ({response.Error ?? "HTTP " + response.Status})."] });
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(response.Body);
        }
        catch (JsonException)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["manifest"] = ["The manifest is not valid JSON."] });
        }

        using (document)
        {
            var parsed = ManifestParser.Parse(document.RootElement);
            if (!parsed.Ok)
            {
                throw Problems.Validation(parsed.Errors);
            }

            return (response.Body, parsed.Manifest!);
        }
    }

    private async Task<(InstallRow, PluginManifest)> LoadAsync(string installId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var row = await db.Installs.AsNoTracking().SingleOrDefaultAsync(x => x.Id == installId && x.TenantId == tenantId, ct) ?? throw Problems.NotFound("Plugin not found");
        return (row, PluginStore.ParseStored(row) ?? throw Problems.NotFound("Plugin not found"));
    }

    private async Task<(InstallRow, PluginManifest)> LoadTrackedAsync(string installId, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var row = await db.Installs.SingleOrDefaultAsync(x => x.Id == installId && x.TenantId == tenantId, ct) ?? throw Problems.NotFound("Plugin not found");
        return (row, PluginStore.ParseStored(row) ?? throw Problems.NotFound("Plugin not found"));
    }
}
