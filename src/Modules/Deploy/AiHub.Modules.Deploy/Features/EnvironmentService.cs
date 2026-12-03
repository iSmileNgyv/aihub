using System.Text.RegularExpressions;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Deploy.Features;

internal sealed partial class EnvironmentService(DeployDbContext db, DeployScope scope, IRunnerDirectory runners, IPrefixedIdGenerator ids, TimeProvider clock,
    Plugins.Contracts.IPluginDeployTargets? plugins = null)
{
    private const int MaxEnvironments = 10;
    private const int FirstPortOffset = 100;

    public async Task<IReadOnlyList<EnvironmentView>> ListAsync(string projectId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.ProjectAsync(caller, projectId, ct);
        var rows = await db.Environments.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.ProjectId == projectId).OrderBy(x => x.CreatedAt).ToListAsync(ct);
        var currentIds = rows.Where(x => x.CurrentDeploymentId != null).Select(x => x.CurrentDeploymentId!).ToList();
        var current = await db.Deployments.AsNoTracking().Where(x => currentIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        return rows.Select(x => EnvironmentView.From(x, x.CurrentDeploymentId is { } id ? current.GetValueOrDefault(id) : null)).ToList();
    }

    public async Task<IReadOnlyList<EnvironmentTarget>> TargetsAsync(string projectId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.ProjectAsync(caller, projectId, ct);
        return await PluginTargetsAsync(caller.TenantId, projectId, ct);
    }

    private async Task<IReadOnlyList<EnvironmentTarget>> PluginTargetsAsync(string tenantId, string projectId, CancellationToken ct) =>
        plugins is null ? [] : (await plugins.ListAsync(tenantId, projectId, ct))
            .DistinctBy(target => target.Type)
            .Select(target => new EnvironmentTarget(Plugins.Contracts.IPluginDeployTargets.Prefix + target.Type, target.Label))
            .ToList();

    public async Task<IReadOnlyList<EnvironmentView>> PutAsync(string projectId, List<EnvironmentInput> input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var info = await scope.ProjectAsync(caller, projectId, ct);
        var errors = new Dictionary<string, string[]>();
        if (input.Count > MaxEnvironments)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["body"] = [$"A project can have at most {MaxEnvironments} environments."] });
        }

        var existing = await db.Environments.Where(x => x.TenantId == caller.TenantId && x.ProjectId == projectId).ToListAsync(ct);
        var servers = (await runners.ListAsync(caller.TenantId, ct)).Select(x => x.Id).ToHashSet();
        var taken = await db.Environments.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.ProjectId != projectId)
            .Select(x => new { x.ServerId, x.Port }).ToListAsync(ct);
        var used = taken.Select(x => (x.ServerId ?? string.Empty, x.Port)).ToHashSet();
        var now = clock.GetUtcNow();
        var kept = new List<EnvironmentRow>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<EnvironmentTarget>? offered = null;

        for (var i = 0; i < input.Count; i++)
        {
            var item = input[i];
            var key = $"[{i}]";
            var name = item.Name?.Trim() ?? string.Empty;
            if (!NamePattern().IsMatch(name))
            {
                errors[key + ".name"] = ["Use 1-40 letters, digits, spaces, dots, dashes or underscores."];
                continue;
            }

            if (!names.Add(name))
            {
                errors[key + ".name"] = ["Environment names must be unique."];
                continue;
            }

            var row = item.Id is null ? null : existing.SingleOrDefault(x => x.Id == item.Id) ?? throw Problems.NotFound("Environment not found");
            row ??= existing.SingleOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));
            var kind = item.Kind ?? row?.Kind ?? Infer(name);
            if (!EnvKinds.All.Contains(kind))
            {
                errors[key + ".kind"] = ["Use preview, staging or production."];
                continue;
            }

            var serverId = item.ServerId ?? row?.ServerId ?? info.RunnerId;
            if (!servers.Contains(serverId))
            {
                errors[key + ".server_id"] = ["That server does not exist."];
                continue;
            }

            var port = item.Port ?? row?.Port ?? NextPort(info, serverId, used, kept);
            if (!PortRules.Valid(port))
            {
                errors[key + ".port"] = [$"Use a port between {PortRules.Min} and {PortRules.Max}."];
                continue;
            }

            if (used.Contains((serverId, port)) || kept.Any(x => (x.ServerId ?? string.Empty) == serverId && x.Port == port) || serverId == info.RunnerId && port == info.PreviewPort)
            {
                errors[key + ".port"] = [$"Port {port} is already used on that server."];
                continue;
            }

            if (row?.CurrentDeploymentId is not null && (row.Port != port || (row.ServerId ?? info.RunnerId) != serverId))
            {
                errors[key + ".port"] = ["Create a new environment to move a live release to a different port or server."];
                continue;
            }

            var isProtected = kind == EnvKinds.Production || (item.Protected ?? row?.Protected ?? false);
            var autoDeploy = item.AutoDeploy ?? row?.AutoDeploy ?? false;
            if (autoDeploy && ProductionGate.RequiresApproval(kind, isProtected))
            {
                errors[key + ".auto_deploy"] = ["Protected and production environments need an owner's approval, so they cannot deploy by themselves."];
                continue;
            }

            var source = item.DefaultSource ?? (row?.DefaultSourceType is null ? null : new DeploySourceView(row.DefaultSourceType, row.DefaultSourceName!));
            if (autoDeploy && source is null && info.DefaultBranch is { } defaultBranch)
            {
                source = new DeploySourceView(SourceTypes.Branch, defaultBranch);
            }

            if (source is not null && !SourceRules.IsValid(source.Type, source.Name))
            {
                errors[key + ".default_source"] = ["Choose a branch, release, tag or commit."];
                continue;
            }

            if (autoDeploy && source?.Type != SourceTypes.Branch)
            {
                errors[key + ".auto_deploy"] = ["Auto-deploy follows a branch: choose a branch as the source."];
                continue;
            }

            var preChecks = (item.PreChecks ?? (row is null ? [.. CheckNames.DefaultPreChecks] : Json.Read<List<string>>(row.PreChecksJson, []))).Distinct().ToList();
            if (preChecks.Any(x => !CheckNames.FromYaml.ContainsKey(x)))
            {
                errors[key + ".pre_checks"] = ["Use build, test, lint, secrets, migrations or health."];
                continue;
            }

            var pipeline = item.Pipeline ?? (row is null ? [.. PipelineSteps.All] : Json.Read<List<string>>(row.PipelineJson, [.. PipelineSteps.All]));
            if (pipeline.Any(x => !PipelineSteps.All.Contains(x)) || PipelineSteps.Mandatory.Any(x => !pipeline.Contains(x)))
            {
                errors[key + ".pipeline"] = [$"Pipeline steps must include {string.Join(", ", PipelineSteps.Mandatory)}."];
                continue;
            }

            var health = item.HealthPath ?? row?.HealthPath ?? string.Empty;
            if (health.Length > 0 && (health[0] != '/' || health.Length > 200 || health.Any(char.IsWhiteSpace)))
            {
                errors[key + ".health_path"] = ["Start the health path with / and use no spaces."];
                continue;
            }

            var url = item.Url is null ? row?.Url : item.Url.Trim().Length == 0 ? null : item.Url.Trim();
            if (url is { Length: > 200 } || url is not null && url.Any(char.IsWhiteSpace))
            {
                errors[key + ".url"] = ["Use a domain or URL without spaces."];
                continue;
            }

            var target = item.HasTargetId ? item.TargetId : row?.TargetId;
            if (target?.StartsWith(Plugins.Contracts.IPluginDeployTargets.Prefix, StringComparison.Ordinal) == true)
            {
                if (target != row?.TargetId && (offered ??= await PluginTargetsAsync(caller.TenantId, projectId, ct)).All(x => x.Id != target))
                {
                    errors[key + ".target_id"] = ["No enabled plugin provides that deploy target."];
                    continue;
                }
            }
            else if (target is not null && info.Apps.All(x => x.Name != target))
            {
                errors[key + ".target_id"] = ["That app is not part of the project."];
                continue;
            }

            if (row is null)
            {
                row = new EnvironmentRow { Id = ids.Create("env"), TenantId = caller.TenantId, ProjectId = projectId, Name = name, Kind = kind, CreatedAt = now, UpdatedAt = now };
                db.Environments.Add(row);
            }

            row.Name = name;
            row.Kind = kind;
            row.ServerId = serverId;
            row.TargetId = target;
            row.Port = port;
            row.Url = url;
            row.HealthPath = health;
            row.AutoDeploy = autoDeploy;
            row.Protected = isProtected;
            row.DefaultSourceType = source?.Type;
            row.DefaultSourceName = source?.Name;
            row.PreChecksJson = Json.Write(preChecks);
            row.PipelineJson = Json.Write(PipelineSteps.All.Where(pipeline.Contains).ToList());
            row.UpdatedAt = now;
            kept.Add(row);
        }

        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }

        foreach (var gone in existing.Where(x => kept.All(k => k.Id != x.Id)))
        {
            if (await db.Deployments.AnyAsync(x => x.EnvironmentId == gone.Id, ct))
            {
                throw Problems.Conflict("environment_in_use", $"{gone.Name} has deployments", "Environments with a deploy history cannot be removed.");
            }

            db.Environments.Remove(gone);
        }

        await db.SaveChangesAsync(ct);
        return await ListAsync(projectId, ct);
    }

    private static string Infer(string name) =>
        name.Contains("prod", StringComparison.OrdinalIgnoreCase) ? EnvKinds.Production : name.Contains("prev", StringComparison.OrdinalIgnoreCase) ? EnvKinds.Preview : EnvKinds.Staging;

    private static int NextPort(ProjectDeployInfo info, string serverId, HashSet<(string, int)> used, List<EnvironmentRow> kept)
    {
        var port = Math.Max(PortRules.Min, info.PreviewPort + FirstPortOffset);
        while (used.Contains((serverId, port)) || kept.Any(x => x.ServerId == serverId && x.Port == port))
        {
            port++;
        }

        return port;
    }

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 ._\-]{0,39}$")]
    private static partial Regex NamePattern();
}
