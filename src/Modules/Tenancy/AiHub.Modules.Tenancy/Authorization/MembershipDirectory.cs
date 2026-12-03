using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tenancy.Domain;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Authorization;

internal sealed class MembershipDirectory(AccessSnapshotProvider snapshots, TenancyDbContext db) : IMembershipDirectory
{
    public async Task<bool> IsActiveMemberAsync(string tenantId, string userId, CancellationToken ct) =>
        (await snapshots.GetAsync(tenantId, userId, ct)).IsMember;

    public async Task<bool> TenantExistsAsync(string tenantId, CancellationToken ct) =>
        await snapshots.VersionAsync(tenantId, ct) > 0;

    public async Task<IReadOnlyList<string>> ActiveTenantIdsAsync(string userId, CancellationToken ct) =>
        await db.Members.AsNoTracking()
            .Where(m => m.UserId == userId && m.Status == MemberStatus.Active)
            .Select(m => m.TenantId).Distinct().OrderBy(t => t).ToListAsync(ct);
}

/// <summary>Writes platform admin actions to <c>tenancy.platform_audit_log</c> immediately (not part of any unit of work).</summary>
internal sealed class PlatformAuditLog(TenancyDbContext db, AiHub.BuildingBlocks.Ids.IPrefixedIdGenerator ids, TimeProvider clock) : IPlatformAuditLog
{
    public async Task RecordAsync(PlatformAuditEntry entry, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        var id = ids.Create(TenancyConstants.IdPrefixes.Audit);
        var at = clock.GetUtcNow();
        // The table name is a literal (it equals TenancyConstants.Schema + AuditTable); values are parameters.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO tenancy.platform_audit_log (id, at, user_id, tenant_id, action, resource, method, path, trace_id)
            VALUES ({id}, {at}, {entry.UserId}, {entry.TenantId}, {entry.Action}, {entry.Resource}, {entry.Method}, {entry.Path}, {entry.TraceId})
            """, ct);
    }
}
