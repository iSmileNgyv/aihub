using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Features.Vps;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Runners.Persistence;

internal static class RunnerScope
{
    public static bool IsPlatformStation(this RunnerRow row) =>
        row.TenantId == PlatformStationScope.OwnerId && row.Kind == RunnerProtocol.StationKind;

    public static IQueryable<RunnerRow> VisibleCandidates(this IQueryable<RunnerRow> runners, string tenantId) =>
        runners.Where(row => (row.TenantId == tenantId && row.TenantId != PlatformStationScope.OwnerId) ||
            (row.TenantId == PlatformStationScope.OwnerId && row.Kind == RunnerProtocol.StationKind));

    public static async Task AssignPlatformOwnershipAsync(RunnersDbContext db, string[] platformIds, CancellationToken ct)
    {
        if (platformIds.Length == 0) return;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var stations = db.Runners.Where(row => row.Kind == RunnerProtocol.StationKind && platformIds.Contains(row.Id));
        await stations.Where(row => row.TenantId != PlatformStationScope.OwnerId)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.TenantId, PlatformStationScope.OwnerId), ct);
        await db.EnrollmentTokens.Where(token => token.TenantId != PlatformStationScope.OwnerId &&
                stations.Any(row => row.Id == token.RunnerId))
            .ExecuteUpdateAsync(set => set.SetProperty(token => token.TenantId, PlatformStationScope.OwnerId), ct);
        await transaction.CommitAsync(ct);
    }
}

internal sealed class RunnerAccess(RunnersDbContext db, IProjectDirectory projects, IOptions<VpsOptions> vps)
{
    public async Task<RunnerRow> GetAsync(string tenantId, string runnerId, CancellationToken ct, bool platformAdmin = false)
    {
        var row = await db.Runners.AsNoTracking().VisibleCandidates(tenantId)
            .SingleOrDefaultAsync(row => row.Id == runnerId, ct);
        if (row is null || (row.IsPlatformStation() && !platformAdmin &&
            !vps.Value.PlatformRunnerIds.Contains(runnerId) &&
            !(await projects.BoundRunnerIdsAsync(tenantId, ct)).Contains(runnerId)))
        {
            throw Problems.NotFound("Runner not found");
        }

        return row;
    }
}
