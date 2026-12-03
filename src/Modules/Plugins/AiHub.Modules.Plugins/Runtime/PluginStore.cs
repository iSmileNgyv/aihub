using System.Text.Json;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Domain;
using AiHub.Modules.Plugins.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Plugins.Runtime;

internal sealed record ActivePlugin(InstallRow Install, PluginManifest Manifest);

internal static class Kinds
{
    public const string Hook = "hook";
    public const string Settings = "settings";
    public const string Admin = "admin";
    public const string Action = "action";
}

internal sealed class PluginStore(PluginsDbContext db, IPrefixedIdGenerator ids, TimeProvider clock) : IPluginWorkspacePaths
{
    public async Task<IReadOnlyList<string>> GetTrackedPathsAsync(string tenantId, string projectId, CancellationToken ct) =>
        (await ActiveAsync(tenantId, projectId, ct)).SelectMany(plugin => plugin.Manifest.TrackedPaths).Distinct(StringComparer.Ordinal).ToArray();

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static PluginManifest? ParseStored(InstallRow row)
    {
        using var document = JsonDocument.Parse(row.ManifestJson);
        return ManifestParser.Parse(document.RootElement).Manifest;
    }

    /// <summary>Plugins enabled for the tenant and, when a project is given, for that project too (oldest install first).</summary>
    public async Task<List<ActivePlugin>> ActiveAsync(string tenantId, string? projectId, CancellationToken ct)
    {
        var installs = await db.Installs.AsNoTracking().Where(x => x.TenantId == tenantId && x.Enabled).OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).ToListAsync(ct);
        if (projectId is not null && installs.Count > 0)
        {
            var enabled = await db.ProjectEnables.AsNoTracking()
                .Where(x => x.TenantId == tenantId && x.ProjectId == projectId && x.Enabled).Select(x => x.InstallId).ToListAsync(ct);
            installs = installs.Where(x => enabled.Contains(x.Id)).ToList();
        }

        return installs.Select(x => ParseStored(x) is { } manifest ? new ActivePlugin(x, manifest) : null).OfType<ActivePlugin>().ToList();
    }

    public AuditRow NewAudit(InstallRow install, string kind, string action, string? projectId = null, string? actor = null, string? status = null,
        string? decision = null, string? reason = null, int? attempt = null, int? durationMs = null, string? idempotencyKey = null, object? detail = null) =>
        new()
        {
            Id = ids.Create("pla"), TenantId = install.TenantId, InstallId = install.Id, PluginId = install.PluginId, ProjectId = projectId, Kind = kind,
            Action = action, Actor = actor, Status = status, Decision = decision, Reason = reason is { Length: > 500 } ? reason[..500] : reason, Attempt = attempt,
            DurationMs = durationMs, IdempotencyKey = idempotencyKey, DetailJson = detail is null ? null : JsonSerializer.Serialize(detail, Json), CreatedAt = clock.GetUtcNow(),
        };

    public void Audit(InstallRow install, string kind, string action, string? projectId = null, string? actor = null, string? status = null, object? detail = null) =>
        db.Audit.Add(NewAudit(install, kind, action, projectId, actor, status, detail: detail));
}
