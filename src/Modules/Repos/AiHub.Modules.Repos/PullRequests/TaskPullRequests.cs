using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Repos.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Repos.PullRequests;

internal sealed class TaskPullRequests(ReposDbContext db) : ITaskPullRequests
{
    public async Task<IReadOnlyList<TaskPullRequest>> ForTasksAsync(string tenantId, IReadOnlyCollection<string> taskIds,
        CancellationToken cancellationToken)
    {
        var ids = taskIds.ToArray();
        var rows = await db.PullRequests.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.TaskId != null && ids.Contains(x.TaskId))
            .OrderBy(x => x.CreatedAt).ToListAsync(cancellationToken);
        return rows.GroupBy(x => x.TaskId!).Select(group => group.Last())
            .Select(x => new TaskPullRequest(x.TaskId!, x.Id, x.State)).ToList();
    }
}
