using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Runtime;

internal sealed class ProjectPreviewRuntime(ProjectsDbContext db, StationClient station) : IProjectPreview
{
    // Hash only install inputs. The same filesystem check works for both repository engines, including uncommitted files.
    private const string FingerprintCommand = """
        find . \( -name .git -o -name .vcs -o -name .aihub -o -name node_modules -o -name vendor \
            -o -name .next -o -name target -o -name obj -o -name bin -o -name .venv \) -prune -o \
            -type f \( -name package.json -o -name package-lock.json -o -name npm-shrinkwrap.json \
            -o -name pnpm-lock.yaml -o -name yarn.lock -o -name composer.json -o -name composer.lock \
            -o -name 'requirements*.txt' -o -name pyproject.toml -o -name pom.xml -o -name '*.gradle' \
            -o -name '*.gradle.kts' -o -name Cargo.toml -o -name Cargo.lock -o -name '*.csproj' \
            -o -name '*.props' -o -name go.mod -o -name go.sum \) -exec cksum {} + | LC_ALL=C sort | cksum
        """;

    private IQueryable<ProjectRow> ForProject(string tenantId, string projectId) =>
        db.Projects.Where(x => x.TenantId == tenantId && x.Id == projectId && x.ArchivedAt == null);

    public async Task<ProjectPreview> GetAsync(string tenantId, string projectId, CancellationToken ct)
    {
        var row = await ForProject(tenantId, projectId).AsNoTracking().SingleOrDefaultAsync(ct)
            ?? throw Problems.NotFound("Project not found");
        return new ProjectPreview(row.PreviewRef ?? row.DefaultBranch, row.PreviewTaskId, row.PreviewBaseRef, row.PreviewCanSwitch);
    }

    public async Task SetAsync(string tenantId, string projectId, ProjectPreview preview, bool restart, CancellationToken ct)
    {
        var project = ForProject(tenantId, projectId);
        await project.ExecuteUpdateAsync(update => update
            .SetProperty(x => x.PreviewRef, preview.Ref)
            .SetProperty(x => x.PreviewTaskId, preview.TaskId)
            .SetProperty(x => x.PreviewBaseRef, preview.BaseRef)
            .SetProperty(x => x.PreviewCanSwitch, preview.CanSwitch)
            .SetProperty(x => x.PreviewRestartPending, x => x.PreviewRestartPending || (restart &&
                (x.RuntimeState == RuntimeStates.Running || x.RuntimeState == RuntimeStates.Starting || x.RuntimeState == RuntimeStates.Crashed))), ct);
    }

    public async Task<string?> DependencyFingerprintAsync(string tenantId, string projectId, CancellationToken ct)
    {
        var row = await ForProject(tenantId, projectId).AsNoTracking().SingleOrDefaultAsync(ct)
            ?? throw Problems.NotFound("Project not found");
        if (row.RuntimeState is RuntimeStates.Sleeping or RuntimeStates.Stopped)
        {
            return null;
        }

        try
        {
            var (_, output) = await station.RunAsync(tenantId, row.RunnerId, "exec.run",
                new { worktree_id = projectId, command = FingerprintCommand, timeout_s = 30 }, ct: ct);
            if (output.GetProperty("exit_code").GetInt32() != 0 || !string.IsNullOrWhiteSpace(output.GetProperty("stderr_tail").GetString()))
            {
                throw Problems.Conflict("preview_dependencies_unavailable", "Could not read the preview dependencies");
            }

            return output.GetProperty("stdout_tail").GetString()?.Trim();
        }
        catch (StationException failure)
        {
            throw new ProblemException(502, failure.Code, "Could not check preview dependencies", failure.Message);
        }
    }
}
