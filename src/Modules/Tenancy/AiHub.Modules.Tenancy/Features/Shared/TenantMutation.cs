using System.Data.Common;
using AiHub.Modules.Tenancy.Authorization;
using AiHub.Modules.Tenancy.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AiHub.Modules.Tenancy.Features.Shared;

/// <summary>
/// Unit of work for changes to roles, grants and memberships: locks the tenant row (serializing concurrent changes, which
/// also makes the last-owner check race free), saves, bumps the tenant's authorization version in the same transaction
/// and drops per-request cached state.
/// </summary>
internal sealed class TenantMutation(TenancyDbContext db, AccessSnapshotProvider snapshots)
{
    private const string LockSql = "SELECT 1 FROM " + TenancyConstants.Schema + ".tenants WHERE id = {0} FOR UPDATE";
    private const string BumpSql = "UPDATE " + TenancyConstants.Schema + ".tenants SET authz_version = authz_version + 1 WHERE id = {0}";

    public Task<T> RunAsync<T>(string tenantId, Func<Task<T>> work, CancellationToken ct) =>
        RunAsync(tenantId, _ => work(), ct);

    public async Task<T> RunAsync<T>(string tenantId, Func<DbTransaction, Task<T>> work, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync(LockSql, [tenantId], ct);
        var result = await work(transaction.GetDbTransaction());
        await db.SaveChangesAsync(ct);
        await db.Database.ExecuteSqlRawAsync(BumpSql, [tenantId], ct);
        await transaction.CommitAsync(ct);
        snapshots.Invalidate();
        return result;
    }
}
