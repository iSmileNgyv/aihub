using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Plugins.Runtime;

/// <summary>Removes the per-project plugin enables and settings of a project that is gone.</summary>
internal sealed class ProjectLifecycle(PluginsDbContext db) : IPluginProjectLifecycle
{
    public async Task ProjectRemovedAsync(string tenantId, string projectId, CancellationToken cancellationToken)
    {
        await db.ProjectEnables.Where(x => x.TenantId == tenantId && x.ProjectId == projectId).ExecuteDeleteAsync(cancellationToken);
        await db.Settings.Where(x => x.TenantId == tenantId && x.ProjectId == projectId).ExecuteDeleteAsync(cancellationToken);
    }
}
