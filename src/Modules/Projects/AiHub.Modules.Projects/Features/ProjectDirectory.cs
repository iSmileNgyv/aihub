using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Features;

internal sealed class ProjectDirectory(ProjectsDbContext db) : IProjectDirectory
{
    public async Task<ProjectExecutionInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken)
    {
        var row = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == projectId && x.ArchivedAt == null, cancellationToken);
        return row is null ? null : new ProjectExecutionInfo(row.Id, row.Name, row.RunnerId, row.Id, row.Engine, row.Status == ProjectStatuses.Ready, row.VpsId);
    }

    public Task<bool> OwnsTaskWorktreeAsync(string tenantId, string projectId, string worktreeId, CancellationToken ct) =>
        db.TaskPreviews.AnyAsync(row => row.TenantId == tenantId && row.ProjectId == projectId && row.WorktreeId == worktreeId, ct);

    public Task<string[]> BoundRunnerIdsAsync(string tenantId, CancellationToken ct) =>
        db.Projects.Where(row => row.TenantId == tenantId && row.ArchivedAt == null)
            .Select(row => row.RunnerId).Distinct().ToArrayAsync(ct);

    public async Task<IReadOnlyList<ProjectExecutionInfo>> ListByRunnerAsync(string tenantId, string runnerId, CancellationToken cancellationToken)
    {
        var rows = await db.Projects.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.RunnerId == runnerId && x.ArchivedAt == null && x.Status == ProjectStatuses.Ready)
            .OrderBy(x => x.Name).ToListAsync(cancellationToken);
        return rows.Select(row => new ProjectExecutionInfo(row.Id, row.Name, row.RunnerId, row.Id, row.Engine, true, row.VpsId)).ToList();
    }
}

internal sealed class ProjectDeployDirectory(ProjectsDbContext db) : IProjectDeployInfo
{
    public async Task<ProjectDeployInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken)
    {
        var row = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == projectId && x.ArchivedAt == null && x.Status == ProjectStatuses.Ready, cancellationToken);
        if (row is null)
        {
            return null;
        }

        var detection = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == row.Id, cancellationToken);
        var apps = detection is null
            ? []
            : ProjectView.ServicesOf(detection).Where(x => x.Enabled && x.Kind == AiHub.Modules.Projects.Detection.ServiceKinds.App)
                .Select(x => new DeployApp(x.Name, string.IsNullOrEmpty(x.Path) ? "." : x.Path, x.StackId, x.Port, x.Preview, x.Runtime)).ToList();
        return new ProjectDeployInfo(row.Id, row.Name, row.RunnerId, row.Id, row.Engine, row.DefaultBranch, row.Port, apps);
    }
}

internal sealed class ProjectPreviewAddress(ProjectsDbContext db, AiHub.Modules.Projects.Runtime.IPreviewUrlProvider previews) : IProjectPreviewAddress
{
    public async Task<string?> GetAddressAsync(string tenantId, string projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking()
            .SingleOrDefaultAsync(row => row.TenantId == tenantId && row.Id == projectId && row.ArchivedAt == null, ct);
        return project is null ? null : previews.UrlFor(project);
    }
}
