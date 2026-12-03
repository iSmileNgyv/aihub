using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Plugins.Domain;
using AiHub.Modules.Plugins.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Plugins.Runtime;

internal sealed record ResolvedSettings(IReadOnlyDictionary<string, JsonElement> Values, IReadOnlyDictionary<string, string> Secrets);

internal sealed record SettingsView(JsonElement? Schema, Dictionary<string, JsonElement> Values, Dictionary<string, JsonElement> Effective, List<string> SecretsSet,
    List<string> EditableKeys);

/// <summary>Per-tenant and per-project plugin settings; secrets are encrypted with the platform key ring and never returned.</summary>
internal sealed class SettingsService(PluginsDbContext db, PluginVault vault, PluginStore store, TimeProvider clock)
{
    public const string TenantLevel = "";

    public async Task<ResolvedSettings> ResolveAsync(InstallRow install, PluginManifest manifest, string? projectId, CancellationToken ct)
    {
        var values = SettingsSchema.Defaults(manifest.SettingsSchema);
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var level in projectId is null ? new[] { TenantLevel } : [TenantLevel, projectId])
        {
            var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(x => x.InstallId == install.Id && x.ProjectId == level, ct);
            if (row is null)
            {
                continue;
            }

            foreach (var (key, value) in ReadValues(row))
            {
                values[key] = value;
            }

            foreach (var (key, value) in ReadSecrets(install, row))
            {
                secrets[key] = value;
            }
        }

        return new ResolvedSettings(values, secrets);
    }

    public async Task<SettingsView> ViewAsync(InstallRow install, PluginManifest manifest, string? projectId, CancellationToken ct)
    {
        var level = projectId ?? TenantLevel;
        var row = await db.Settings.AsNoTracking().SingleOrDefaultAsync(x => x.InstallId == install.Id && x.ProjectId == level, ct);
        var effective = (await ResolveAsync(install, manifest, projectId, ct)).Values.ToDictionary(x => x.Key, x => x.Value);
        var properties = SettingsSchema.Properties(manifest.SettingsSchema);
        var secretKeys = row is null ? [] : ReadSecrets(install, row).Keys.Order(StringComparer.Ordinal).ToList();
        foreach (var key in properties.Where(p => SettingsSchema.IsSecret(p.Value)).Select(p => p.Key))
        {
            effective.Remove(key);
        }

        var editable = properties.Where(p => projectId is null || SettingsSchema.Override(p.Value) != ProjectOverride.None).Select(p => p.Key).ToList();
        return new SettingsView(manifest.SettingsSchema, row is null ? [] : ReadValues(row), effective, secretKeys, editable);
    }

    public async Task PutAsync(InstallRow install, PluginManifest manifest, string? projectId, Dictionary<string, JsonElement> incoming, string actor, CancellationToken ct)
    {
        var level = projectId ?? TenantLevel;
        var properties = SettingsSchema.Properties(manifest.SettingsSchema);
        var errors = new Dictionary<string, string[]>();
        var row = await db.Settings.SingleOrDefaultAsync(x => x.InstallId == install.Id && x.ProjectId == level, ct);
        var oldValues = row is null ? [] : ReadValues(row);
        var secrets = row is null ? new Dictionary<string, string>(StringComparer.Ordinal) : ReadSecrets(install, row);
        var newValues = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var secretChanges = new List<string>();
        var toValidate = new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        foreach (var (key, value) in incoming)
        {
            if (!properties.TryGetValue(key, out var property))
            {
                errors["values." + key] = ["Unknown setting."];
                continue;
            }

            if (projectId is not null && SettingsSchema.Override(property) == ProjectOverride.None)
            {
                errors["values." + key] = ["This setting can only be changed for the whole tenant."];
                continue;
            }

            if (SettingsSchema.IsSecret(property))
            {
                if (value.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (value.ValueKind != JsonValueKind.String)
                {
                    errors["values." + key] = ["Expected string."];
                }
                else if (value.GetString()!.Length == 0)
                {
                    if (secrets.Remove(key))
                    {
                        secretChanges.Add(key);
                    }
                }
                else
                {
                    secrets[key] = value.GetString()!;
                    secretChanges.Add(key);
                    toValidate[key] = value;
                }

                continue;
            }

            if (value.ValueKind != JsonValueKind.Null)
            {
                newValues[key] = value.Clone();
                toValidate[key] = value;
            }
        }

        foreach (var (key, problems) in SettingsSchema.Validate(manifest.SettingsSchema, toValidate, requireRequired: false))
        {
            errors[key] = problems;
        }

        if (projectId is not null)
        {
            var tenant = await ResolveAsync(install, manifest, null, ct);
            foreach (var (key, value) in newValues.Where(v => SettingsSchema.Override(properties[v.Key]) == ProjectOverride.Tighten))
            {
                if (tenant.Values.TryGetValue(key, out var base_) && !errors.ContainsKey("values." + key) && !SettingsSchema.IsTighter(properties[key], base_, value))
                {
                    errors["values." + key] = ["A project may only tighten this setting."];
                }
            }
        }
        else
        {
            var present = newValues.Keys.Concat(secrets.Keys).ToHashSet(StringComparer.Ordinal);
            var defaults = SettingsSchema.Defaults(manifest.SettingsSchema).Keys;
            foreach (var (key, problems) in SettingsSchema.Validate(manifest.SettingsSchema, new Dictionary<string, JsonElement>(), requireRequired: true,
                         present.Concat(defaults).ToHashSet(StringComparer.Ordinal)))
            {
                errors[key] = problems;
            }
        }

        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }

        var changed = newValues.Keys.Union(oldValues.Keys).Where(k => !newValues.TryGetValue(k, out var n) || !oldValues.TryGetValue(k, out var o) || n.GetRawText() != o.GetRawText())
            .Order(StringComparer.Ordinal).ToList();
        var now = clock.GetUtcNow();
        if (row is null)
        {
            row = new SettingsRow { InstallId = install.Id, ProjectId = level, TenantId = install.TenantId, UpdatedBy = actor, UpdatedAt = now };
            db.Settings.Add(row);
        }

        row.ValuesJson = JsonSerializer.Serialize(newValues);
        row.ProtectedSecrets = secrets.Count == 0 ? string.Empty
            : vault.ProtectSettings(install.TenantId, install.Id, level, JsonSerializer.Serialize(secrets));
        row.UpdatedBy = actor;
        row.UpdatedAt = now;
        store.Audit(install, Kinds.Settings, projectId is null ? "tenant_settings.updated" : "project_settings.updated", projectId, actor,
            detail: new { changed_keys = changed, secret_keys_changed = secretChanges.Distinct().Order(StringComparer.Ordinal).ToList() });
        await db.SaveChangesAsync(ct);
    }

    private static Dictionary<string, JsonElement> ReadValues(SettingsRow row) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.ValuesJson) ?? [];

    private Dictionary<string, string> ReadSecrets(InstallRow install, SettingsRow row) =>
        string.IsNullOrEmpty(row.ProtectedSecrets) ? new Dictionary<string, string>(StringComparer.Ordinal)
            : JsonSerializer.Deserialize<Dictionary<string, string>>(vault.UnprotectSettings(install.TenantId, install.Id, row.ProjectId, row.ProtectedSecrets))
              ?? new Dictionary<string, string>(StringComparer.Ordinal);
}
