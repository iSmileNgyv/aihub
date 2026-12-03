using AiHub.Modules.Tenancy.Persistence;
using Iso.Access;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tenancy.Authorization;

internal sealed class OperationAccessStore(TenancyDbContext db) : IAccessStore
{
    public Task<bool?> GetStepUpOverrideAsync(string scope, string operation, CancellationToken ct) =>
        db.Set<StepUpOverride>().Where(row => row.Scope == scope && row.Operation == operation)
            .Select(row => (bool?)row.Required).SingleOrDefaultAsync(ct);

    public async Task<IReadOnlyDictionary<string, bool>> GetStepUpOverridesAsync(string scope, CancellationToken ct) =>
        await db.Set<StepUpOverride>().AsNoTracking().Where(row => row.Scope == scope)
            .ToDictionaryAsync(row => row.Operation, row => row.Required, StringComparer.Ordinal, ct);

    public Task SetStepUpOverrideAsync(string scope, string operation, bool required, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO tenancy.access_step_up (scope, operation, requires_step_up) VALUES ({scope}, {operation}, {required})
            ON CONFLICT (scope, operation) DO UPDATE SET requires_step_up = EXCLUDED.requires_step_up
            """, ct);
}
