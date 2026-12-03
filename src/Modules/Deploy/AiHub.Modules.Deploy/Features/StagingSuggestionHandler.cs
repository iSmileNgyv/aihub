using System.Text.Json.Serialization;
using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Projects.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Deploy.Features;

internal sealed record StagingSuggestion(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EnvironmentId = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Branch = null);

internal sealed class StagingSuggestionHandler(DeployDbContext db, DeployScope scope, PrecheckService probes)
{
    public async Task<StagingSuggestion> GetAsync(string projectId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        if (!await scope.CanAsync(caller, ProjectPermissions.Preview, projectId, ct))
        {
            return new();
        }

        var project = await scope.ProjectAsync(caller, projectId, ct);
        if (project.VcsEngine != "git" || project.DefaultBranch is not { } branch || !SourceRules.IsValid(SourceTypes.Branch, branch))
        {
            return new();
        }

        var environments = await db.Environments.AsNoTracking().Where(env =>
            env.TenantId == caller.TenantId && env.ProjectId == projectId && env.Kind == EnvKinds.Staging &&
            !db.Deployments.Any(deploy => deploy.EnvironmentId == env.Id &&
                DeploymentService.Active.Contains(deploy.Status)))
            .OrderBy(env => env.CreatedAt).ToListAsync(ct);
        var baseRef = Sh.Quote(SourceRules.Revision(SourceTypes.Branch, branch));
        foreach (var env in environments)
        {
            if (env.Protected && (!await scope.CanAsync(caller, ProjectPermissions.Deploy, projectId, ct) ||
                                  !await scope.CanAsync(caller, ProjectPermissions.DeployApprove, projectId, ct)))
            {
                continue;
            }

            string? deployed = null;
            if (env.CurrentDeploymentId is { } current)
            {
                deployed = await db.Deployments.Where(row => row.Id == current && row.ProjectId == projectId &&
                    row.TenantId == caller.TenantId && row.EnvironmentId == env.Id).Select(row => row.Commit).SingleOrDefaultAsync(ct);
                if (deployed is null || !SourceRules.IsValid(SourceTypes.Commit, deployed))
                {
                    continue;
                }
            }

            // rev-list follows both histories, so a staging release ahead of base does not trigger a suggestion.
            var exclude = deployed is null ? "" : $" --not {Sh.Quote(deployed)}";
            var count = await probes.ProbeAsync(caller.TenantId, project,
                $"git rev-list --count --max-count=1 {baseRef}{exclude} --", ct);
            if (count?.Trim() == "1")
            {
                return new(env.Id, branch);
            }
        }

        return new();
    }
}
