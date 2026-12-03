using Microsoft.AspNetCore.Http;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Deploy.Contracts;
using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Deploy.Features;

internal sealed class DeploymentService(DeployDbContext db, DeployScope scope, PrecheckService prechecks, IPrefixedIdGenerator ids, TimeProvider clock,
    IPluginHooks? plugins = null)
{
    internal static readonly string[] Active = [DeploymentStatuses.Queued, DeploymentStatuses.Building, DeploymentStatuses.Deploying];

    public async Task<DeployPrecheckView> PrecheckAsync(string projectId, DeployRequestInput input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var info = await scope.ProjectAsync(caller, projectId, ct);
        var environment = await EnvironmentAsync(caller, projectId, input.EnvironmentId, ct);
        var source = SourceOf(input, environment, info);
        var result = await prechecks.RunAsync(caller, info, environment, source, null, ct, input.TargetId);
        var actions = CheckActions(result.Checks, projectId)
            .Select(x => new DeployActionView(x.Label, x.Method!, x.Href!)).ToList();
        return new DeployPrecheckView(PrecheckRules.Ok(result.Checks), source, result.Commit, result.Checks, actions);
    }

    private static List<ProblemAction> CheckActions(IReadOnlyList<DeployCheck> checks, string projectId)
    {
        var actions = new List<ProblemAction>();
        if (checks.Any(x => x.Name == CheckNames.Secrets && x.Status == CheckStatuses.Failed))
        {
            actions.Add(new("Add the missing variables", "GET", $"/code/{projectId}?mode=settings"));
        }
        if (checks.Any(x => x.Name == CheckNames.Build && x.Code is not null))
        {
            actions.Add(new("Open the project source and fix the failing production check", "GET", $"/code/{projectId}?mode=source"));
        }
        return actions;
    }

    public async Task<DeploymentView> CreateAsync(string projectId, DeployRequestInput input, HttpContext http, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var info = await scope.ProjectAsync(caller, projectId, ct);
        var environment = await EnvironmentAsync(caller, projectId, input.EnvironmentId, ct);
        var source = SourceOf(input, environment, info);
        var productionGate = ProductionGate.RequiresApproval(environment.Kind, environment.Protected);
        if (productionGate && !await scope.CanAsync(caller, ProjectPermissions.Deploy, projectId, ct))
        {
            throw Problems.Forbidden("Deploying to this environment needs the deploy permission");
        }

        await EndpointAuthorizationExtensions.RequireStepUpAsync(http, caller.TenantId, caller.Id,
            productionGate ? ProjectPermissions.Deploy : ProjectPermissions.Preview,
            productionGate ? ProjectPermissions.DeployApprove : null);

        var result = await prechecks.RunAsync(caller, info, environment, source, null, ct, input.TargetId);
        var gate = ProductionGate.Evaluate(environment.Kind, environment.Protected, result.CanApprove, result.Checks);
        if (!gate.Allowed)
        {
            throw gate.Code == "approval_required"
                ? new ProblemException(403, gate.Code, "Owner approval required", gate.Reason)
                : new ProblemException(409, gate.Code!, "The checks did not pass", gate.Reason, actions: CheckActions(result.Checks, projectId));
        }

        await EnsurePluginsAllowAsync(environment, source.Name, caller.Id, ct);
        return await QueueAsync(environment, source, result, caller.Id, "manual", null, ct, targetId: input.TargetId);
    }

    /// <summary>Asks the enabled plugins (<c>deploy.before</c>) whether this deployment may start; a denial or an unavailable fail-closed plugin blocks it.</summary>
    private async Task<HookOutcome> PluginsBeforeAsync(EnvironmentRow environment, string reference, string? actorId, CancellationToken ct)
    {
        if (plugins is null)
        {
            return HookOutcome.Allowed;
        }

        var data = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            environment_id = environment.Id, environment_kind = environment.Kind, @ref = reference, target_id = environment.TargetId,
        });
        return await plugins.DispatchAsync(new HookRequest(environment.TenantId, environment.ProjectId, HookEvents.DeployBefore, data, UserId: actorId), ct);
    }

    private async Task EnsurePluginsAllowAsync(EnvironmentRow environment, string reference, string? actorId, CancellationToken ct)
    {
        var outcome = await PluginsBeforeAsync(environment, reference, actorId, ct);
        if (!outcome.IsAllowed)
        {
            throw new ProblemException(409, "plugin_denied", "A plugin blocked this deployment", outcome.Reason ?? "A plugin denied the deployment.");
        }
    }

    /// <summary>A merge into the environment's branch: deploys when the checks allow it, otherwise records a failed deployment that shows why.</summary>
    public async Task<DeploymentView?> CreateAutoAsync(string tenantId, EnvironmentRow environment, string pullRequestId, CancellationToken ct, string? actorId = null)
    {
        if (environment.DefaultSourceType != SourceTypes.Branch || environment.DefaultSourceName is null || !environment.AutoDeploy
            || ProductionGate.RequiresApproval(environment.Kind, environment.Protected))
        {
            return null;
        }

        var caller = Subject.ForUser(tenantId, "auto");
        var info = await scope.ProjectAsync(caller, environment.ProjectId, ct);
        var source = new DeploySourceView(environment.DefaultSourceType, environment.DefaultSourceName);
        var result = await prechecks.RunAsync(caller, info, environment, source, false, ct);
        var gate = ProductionGate.Evaluate(environment.Kind, environment.Protected, false, result.Checks);
        if (!gate.Allowed)
        {
            return await QueueAsync(environment, source, result, "auto:merge:" + pullRequestId, "merge", null, ct, failure: $"{gate.Code}: {gate.Reason}");
        }

        var outcome = await PluginsBeforeAsync(environment, source.Name, actorId, ct);
        if (!outcome.IsAllowed)
        {
            return await QueueAsync(environment, source, result, "auto:merge:" + pullRequestId, "merge", null, ct, failure: $"plugin_denied: {outcome.Reason}");
        }

        return await QueueAsync(environment, source, result, "auto:merge:" + pullRequestId, "merge", null, ct);
    }

    public async Task<DeploymentView> RollbackAsync(string projectId, string deploymentId, HttpContext http, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.ProjectAsync(caller, projectId, ct);
        var target = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.ProjectId == projectId && x.Id == deploymentId, ct)
            ?? throw Problems.NotFound("Deployment not found");
        var environment = await db.Environments.SingleAsync(x => x.Id == target.EnvironmentId, ct);
        var current = environment.CurrentDeploymentId is null ? null : await db.Deployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == environment.CurrentDeploymentId, ct);
        var history = await HistoryAsync(environment.Id, ct);
        var pick = RollbackPlanner.Pick(history, ReleaseOf(current), deploymentId)
            ?? throw Problems.Conflict("not_rollbackable", "This deployment cannot be rolled back to", "Only earlier deployments that went live can be restored.");
        var protectedEnvironment = ProductionGate.RequiresApproval(environment.Kind, environment.Protected);
        if (protectedEnvironment && !await scope.CanAsync(caller, ProjectPermissions.DeployApprove, projectId, ct))
        {
            throw new ProblemException(403, "approval_required", "Owner approval required", "An owner has to approve deploys to this environment.");
        }

        await EndpointAuthorizationExtensions.RequireStepUpAsync(http, caller.TenantId, caller.Id, ProjectPermissions.Deploy,
            protectedEnvironment ? ProjectPermissions.DeployApprove : null);

        if (await db.Deployments.AnyAsync(x => x.EnvironmentId == environment.Id && Active.Contains(x.Status), ct))
        {
            throw Problems.Conflict("deploy_in_progress", "A deployment is already running in this environment");
        }

        await EnsurePluginsAllowAsync(environment, target.RefName, caller.Id, ct);
        var instant = pick.Instant;
        if (!instant && pick.Commit is null)
        {
            throw Problems.Conflict("release_pruned", "The old release is gone", "The release directory was removed and the commit is unknown, so it cannot be rebuilt.");
        }

        var row = new DeploymentRow
        {
            Id = ids.Create("dpl"), TenantId = caller.TenantId, ProjectId = projectId, EnvironmentId = environment.Id, Kind = environment.Kind == EnvKinds.Production ? "production" : "preview",
            Status = DeploymentStatuses.Queued, RefType = instant ? target.RefType : SourceTypes.Commit, RefName = instant ? target.RefName : pick.Commit!, Commit = target.Commit,
            TargetId = target.TargetId, ReleaseSourceJson = target.ReleaseSourceJson, RollbackOf = deploymentId, TriggeredBy = caller.Id, Trigger = "rollback", Mode = instant ? "instant" : "full",
            ChecksJson = Json.Write(new List<DeployCheck>()), StepsJson = Json.Write(Pending()), CreatedAt = clock.GetUtcNow(),
        };
        db.Deployments.Add(row);
        await db.SaveChangesAsync(ct);
        return DeploymentView.From(row);
    }

    public async Task<IReadOnlyList<RollbackTargetView>> TargetsAsync(string projectId, string deploymentId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var anchor = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.ProjectId == projectId && x.Id == deploymentId, ct)
            ?? throw Problems.NotFound("Deployment not found");
        var environment = await db.Environments.AsNoTracking().SingleAsync(x => x.Id == anchor.EnvironmentId, ct);
        var current = environment.CurrentDeploymentId is null ? null : await db.Deployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == environment.CurrentDeploymentId, ct);
        var names = (await db.Deployments.AsNoTracking().Where(x => x.EnvironmentId == environment.Id).Select(x => new { x.Id, x.RefName }).ToListAsync(ct)).ToDictionary(x => x.Id, x => x.RefName);
        return RollbackPlanner.Targets(await HistoryAsync(environment.Id, ct), ReleaseOf(current))
            .Select(x => new RollbackTargetView(x.Id, x.Commit, names.GetValueOrDefault(x.Id, string.Empty), x.CreatedAt, x.Instant)).ToList();
    }

    public async Task<CursorPage<DeploymentView>> ListAsync(string projectId, string? kind, string? environmentId, string? cursor, int? limit, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.ProjectAsync(caller, projectId, ct);
        var page = PageRequest.Create(cursor, limit);
        var query = db.Deployments.AsNoTracking().Where(x => x.TenantId == caller.TenantId && x.ProjectId == projectId);
        if (kind is not null)
        {
            query = query.Where(x => x.Kind == kind);
        }

        if (environmentId is not null)
        {
            query = query.Where(x => x.EnvironmentId == environmentId);
        }

        if (page.After is { } after)
        {
            query = query.Where(x => string.Compare(x.Id, after) < 0);
        }

        var rows = await query.OrderByDescending(x => x.Id).Take(page.Limit + 1).ToListAsync(ct);
        return CursorPage.From<DeploymentView>(rows.Select(DeploymentView.From).ToList(), page.Limit, x => x.Id);
    }

    public async Task<DeploymentView> GetAsync(string projectId, string deploymentId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var row = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.ProjectId == projectId && x.Id == deploymentId, ct)
            ?? throw Problems.NotFound("Deployment not found");
        return DeploymentView.From(row);
    }

    private async Task<DeploymentView> QueueAsync(
        EnvironmentRow environment, DeploySourceView source, PrecheckResult result, string by, string trigger, string? rollbackOf, CancellationToken ct, string? failure = null, string? targetId = null)
    {
        if (failure is null && await db.Deployments.AnyAsync(x => x.EnvironmentId == environment.Id && Active.Contains(x.Status), ct))
        {
            throw Problems.Conflict("deploy_in_progress", "A deployment is already running in this environment", "Wait for it to finish, then deploy again.");
        }

        var now = clock.GetUtcNow();
        var row = new DeploymentRow
        {
            Id = ids.Create("dpl"), TenantId = environment.TenantId, ProjectId = environment.ProjectId, EnvironmentId = environment.Id,
            Kind = environment.Kind == EnvKinds.Production ? "production" : "preview",
            Status = failure is null ? DeploymentStatuses.Queued : DeploymentStatuses.Failed, RefType = source.Type, RefName = source.Name, Commit = result.Commit,
            TargetId = targetId ?? environment.TargetId, ReleaseSourceJson = result.Release is null ? null : Json.Write(result.Release), RollbackOf = rollbackOf, TriggeredBy = by, Trigger = trigger, Error = failure,
            ChecksJson = Json.Write(result.Checks), StepsJson = Json.Write(Pending()), CreatedAt = now, FinishedAt = failure is null ? null : now,
        };
        db.Deployments.Add(row);
        await db.SaveChangesAsync(ct);
        return DeploymentView.From(row);
    }

    private static List<DeployStepView> Pending() => PipelineSteps.All.Select(x => new DeployStepView(x, StepStatuses.Pending, null, null, null)).ToList();

    private async Task<EnvironmentRow> EnvironmentAsync(Subject caller, string projectId, string? environmentId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(environmentId))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["environment_id"] = ["Choose the environment to deploy to."] });
        }

        return await db.Environments.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.ProjectId == projectId && x.Id == environmentId, ct)
            ?? throw Problems.NotFound("Environment not found");
    }

    private static DeploySourceView SourceOf(DeployRequestInput input, EnvironmentRow environment, ProjectDeployInfo info)
    {
        var source = input.Source
            ?? (input.Ref is { Length: > 0 } reference ? new DeploySourceView(SourceTypes.Branch, reference) : null)
            ?? (environment.DefaultSourceType is { } type && environment.DefaultSourceName is { } name ? new DeploySourceView(type, name) : null)
            ?? (info.DefaultBranch is { } branch ? new DeploySourceView(SourceTypes.Branch, branch) : null);
        if (source is null || !SourceRules.IsValid(source.Type, source.Name))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["source"] = ["Choose a branch, release, tag or commit to deploy."] });
        }

        return source;
    }

    private async Task<List<HistoryEntry>> HistoryAsync(string environmentId, CancellationToken ct) =>
        (await db.Deployments.AsNoTracking().Where(x => x.EnvironmentId == environmentId && x.Mode == "full").ToListAsync(ct))
            .Select(x => new HistoryEntry(x.Id, x.Status, x.CreatedAt, x.ReleaseKept, x.Commit)).ToList();

    /// <summary>The deployment whose release directory is live now: a rollback to a kept release runs the old directory.</summary>
    private static string? ReleaseOf(DeploymentRow? current) => current is null ? null : current.Mode == "instant" ? current.RollbackOf : current.Id;
}
