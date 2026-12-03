using AiHub.Modules.Projects.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Provisioning;

internal static class PortAllocator
{
    public const int MaxPort = 65535;

    /// <summary>The first port at or above <paramref name="start"/> that is not in <paramref name="used"/>.</summary>
    public static int FirstFree(IEnumerable<int> used, int start = ProjectOptions.FirstPort)
    {
        var taken = used.ToHashSet();
        var port = start;
        while (taken.Contains(port))
        {
            port++;
        }

        return port <= MaxPort ? port : throw new InvalidOperationException("No free port on this server");
    }

    /// <summary>
    /// Reserves a port on <paramref name="runnerId"/> inside the caller's transaction. A per-server advisory lock serialises
    /// concurrent allocations; <paramref name="preferred"/> is used when free, otherwise <c>null</c> is returned.
    /// </summary>
    public static async Task<int?> AllocateAsync(ProjectsDbContext db, string runnerId, string projectId, int? preferred, CancellationToken ct) =>
        await AllocateAsync(db, runnerId, projectId, preferred, [], ct);

    public static async Task<int?> AllocateAsync(ProjectsDbContext db, string runnerId, string projectId, int? preferred,
        IReadOnlyList<int> reserved, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({"ports:" + runnerId}))", ct);
        var used = await db.PortAllocations.Where(x => x.RunnerId == runnerId && x.ProjectId != projectId).Select(x => x.Port).ToListAsync(ct);
        used.AddRange(reserved);
        if (preferred is { } wanted && used.Contains(wanted))
        {
            return null;
        }

        var port = preferred ?? FirstFree(used);
        var existing = await db.PortAllocations.SingleOrDefaultAsync(x => x.ProjectId == projectId, ct);
        if (existing is not null)
        {
            db.PortAllocations.Remove(existing);
            await db.SaveChangesAsync(ct);
        }

        db.PortAllocations.Add(new PortAllocationRow { RunnerId = runnerId, Port = port, ProjectId = projectId });
        return port;
    }
}
