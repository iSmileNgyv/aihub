using AiHub.Modules.Deploy.Contracts;
using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Projects.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Deploy.Pipeline;

/// <summary>
/// Runs one deployment on the target station: unpack the source into a separate release directory, install, build the production
/// artifacts, migrate, start the new release next to the live one, health-check it, then move traffic and keep the last releases.
/// A rollback to a kept release skips the build and only starts, checks and switches.
/// </summary>
internal sealed class PipelineRunner(
    DeployDbContext db, StationExec station, IProjectDeployInfo projects, IProjectEnvironment variables, IOptions<DeployOptions> options, TimeProvider clock,
    IPluginDeployTargets? pluginTargets = null)
{
    public async Task RunAsync(DeploymentRow deployment, CancellationToken ct)
    {
        var steps = Json.Read<List<DeployStepView>>(deployment.StepsJson, []);
        var currentStep = PipelineSteps.Checkout;
        var environment = await db.Environments.SingleAsync(x => x.Id == deployment.EnvironmentId, ct);
        var info = await projects.GetAsync(deployment.TenantId, deployment.ProjectId, ct);
        var runner = environment.ServerId ?? info?.RunnerId;
        var active = environment.CurrentDeploymentId is { } currentId
            ? await db.Deployments.AsNoTracking().SingleAsync(x => x.Id == currentId, ct) : null;
        var previousRelease = active?.Mode == "instant" ? active.RollbackOf : active?.Id;
        var releaseId = deployment.Mode == "instant" ? deployment.RollbackOf! : deployment.Id;
        var folder = DeployNames.Release(releaseId);
        var config = options.Value;

        try
        {
            if (deployment.TargetId?.StartsWith(IPluginDeployTargets.Prefix, StringComparison.Ordinal) == true)
            {
                await RunPluginTargetAsync(deployment, environment, steps, ct);
                return;
            }

            if (info is null || runner is null)
            {
                throw new StepFailedException("project_not_ready", "The project is not ready on its server.");
            }

            var instant = deployment.Mode == "instant";
            var manifest = instant
                ? await station.ReadAsync(deployment, runner, environment.Id, folder + "/" + ReleaseFiles.Metadata, ct)
                : null;
            if (instant && manifest is null)
            {
                // Releases from before image-based Deploy have no saved app group.
                instant = false;
                deployment.Mode = "full";
                releaseId = deployment.Id;
                folder = DeployNames.Release(releaseId);
            }

            var project = DeployNames.ReleaseProject(environment.Id, releaseId);
            var enabled = Json.Read<List<string>>(environment.PipelineJson, [.. PipelineSteps.All]).ToHashSet();
            var appPlans = new Dictionary<string, AppPlan>(StringComparer.Ordinal);
            var release = Json.Read<ReleasePlan?>(manifest ?? "null", null);
            if (!instant)
            {
                await SetStepAsync(deployment, steps, currentStep, StepStatuses.Running, ct);
                var revision = deployment.Commit ?? SourceRules.Revision(deployment.RefType, deployment.RefName);
                var checkout = await RunChecked(deployment, runner, currentStep, ProductionScripts.Checkout(info.WorktreeId, folder, revision), ct);
                deployment.Commit = checkout.Lines.Select(x => x.Trim()).LastOrDefault(x => x.StartsWith("AIHUB_COMMIT=", StringComparison.Ordinal))?["AIHUB_COMMIT=".Length..]
                    ?? throw new StepFailedException("checkout_failed", "The station did not return the checked out commit.");
                var source = await station.ReadAsync(deployment, runner, environment.Id, folder + "/source/aihub.yaml", ct);
                var runTests = Json.Read<List<string>>(environment.PreChecksJson, []).Contains("test");
                var selected = Json.Read<ReleaseSource?>(deployment.ReleaseSourceJson ?? "null", null)
                    ?? new ReleaseSource(Apps.Select(info, deployment.TargetId), AihubYamlReader.ReadDatabases(source));
                deployment.ReleaseSourceJson ??= Json.Write(selected);
                foreach (var app in selected.Apps)
                {
                    var plan = BuildPlan(app, source, runTests);
                    if (!appPlans.TryAdd(app.Name, plan))
                    {
                        throw new StepFailedException("invalid_app_name", $"App name {app.Name} is duplicated.");
                    }

                    var file = folder + "/" + ReleaseFiles.Dockerfile(app.Name);
                    await station.WriteAsync(deployment, runner, environment.Id, file, plan.Dockerfile, ct);
                    await station.WriteAsync(deployment, runner, environment.Id, file + ".dockerignore", ReleaseFiles.DockerIgnore, ct);
                }

                if (appPlans.Count == 0)
                {
                    throw new StepFailedException("no_app", "The selected release has no app to deploy.");
                }

                release = new ReleasePlan(appPlans.Values.Select((plan, index) => new ReleaseApp(plan.Name, plan.ContainerPort,
                    index == 0 && !string.IsNullOrEmpty(environment.HealthPath) ? environment.HealthPath : plan.HealthPath)).ToList());
                await WriteReleaseAsync(deployment, environment, runner, releaseId, release, selected.Databases, ct);
            }

            if (release is null || release.Apps.Count == 0)
            {
                throw new StepFailedException("release_missing", "The saved app group could not be restored.");
            }

            if (release.Apps.Count > 1)
            {
                foreach (var name in AppSteps)
                {
                    foreach (var app in release.Apps)
                    {
                        steps.Add(new DeployStepView(Apps.Step(name, app.Name), StepStatuses.Pending, null, null, null));
                    }
                }
            }

            await SetStepAsync(deployment, steps, currentStep, instant ? StepStatuses.Skipped : StepStatuses.Succeeded, ct);
            foreach (var name in AppSteps)
            {
                currentStep = name;
                var skip = instant && PipelineSteps.IsBuildPhase(name) || !enabled.Contains(name) && !PipelineSteps.Mandatory.Contains(name)
                    || name == PipelineSteps.Migrate && (deployment.RollbackOf is not null || appPlans.Values.All(x => x.Migrate is null));
                if (skip)
                {
                    await SetStepAsync(deployment, steps, name, StepStatuses.Skipped, ct);
                    foreach (var app in release.Apps.Where(_ => release.Apps.Count > 1))
                    {
                        await SetStepAsync(deployment, steps, Apps.Step(name, app.Name), StepStatuses.Skipped, ct);
                    }
                    continue;
                }

                deployment.Status = PipelineSteps.IsBuildPhase(name) ? DeploymentStatuses.Building : DeploymentStatuses.Deploying;
                await SetStepAsync(deployment, steps, name, StepStatuses.Running, ct);
                if (name == PipelineSteps.Start)
                {
                    // One Compose operation starts the entire group before any HTTP health check.
                    await RunChecked(deployment, runner, name, ProductionScripts.Up(folder, project), ct);
                }
                foreach (var app in release.Apps)
                {
                    var appStep = release.Apps.Count == 1 ? name : Apps.Step(name, app.Name);
                    currentStep = appStep;
                    var plan = appPlans.GetValueOrDefault(app.Name);
                    var image = DeployNames.Image(environment.Id, releaseId, app.Name);
                    var script = name switch
                    {
                        PipelineSteps.Install or PipelineSteps.Build => ProductionScripts.Build(folder, ReleaseFiles.Dockerfile(app.Name), image, name == PipelineSteps.Install),
                        PipelineSteps.Migrate when plan?.Migrate is { } command => ProductionScripts.Migrate(folder, project, app.Name, command),
                        PipelineSteps.HealthCheck => ProductionScripts.Health(folder, project, app, config.HealthAttempts, config.HealthIntervalSeconds),
                        _ => null,
                    };

                    if (appStep != name && script is not null)
                    {
                        await SetStepAsync(deployment, steps, appStep, StepStatuses.Running, ct);
                    }
                    if (script is not null)
                    {
                        await RunChecked(deployment, runner, appStep, script, ct);
                    }
                    if (appStep != name)
                    {
                        await SetStepAsync(deployment, steps, appStep, script is null && name != PipelineSteps.Start ? StepStatuses.Skipped : StepStatuses.Succeeded, ct);
                    }
                }

                await SetStepAsync(deployment, steps, name, StepStatuses.Succeeded, ct);
            }

            currentStep = PipelineSteps.SwitchTraffic;
            await SetStepAsync(deployment, steps, currentStep, StepStatuses.Running, ct);
            await RunChecked(deployment, runner, currentStep, ProductionScripts.Switch(environment.Id, releaseId, environment.Port), ct);
            // A request cancellation after the station has switched must not record the old release as live.
            await SetStepAsync(deployment, steps, currentStep, StepStatuses.Succeeded, CancellationToken.None);
            await FinishLiveAsync(deployment, environment, runner, CancellationToken.None);
            if (previousRelease is not null && previousRelease != releaseId)
            {
                await CleanupAsync(deployment, runner, environment.Id, previousRelease, remove: false);
            }
        }
        catch (StepFailedException exception)
        {
            if (runner is not null)
            {
                await CleanupAsync(deployment, runner, environment.Id, releaseId, remove: deployment.Mode == "full");
            }
            await FailAsync(deployment, steps, currentStep, exception.Code, exception.Message, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (runner is not null)
            {
                await CleanupAsync(deployment, runner, environment.Id, releaseId, remove: deployment.Mode == "full");
            }
            await FailAsync(deployment, steps, currentStep, "interrupted", "The deployment was interrupted.", CancellationToken.None);
            throw;
        }
    }

    /// <summary>The environment's target type is provided by a plugin: the plugin does the deploy, the platform records the outcome.</summary>
    private async Task RunPluginTargetAsync(DeploymentRow deployment, EnvironmentRow environment, List<DeployStepView> steps, CancellationToken ct)
    {
        foreach (var step in PipelineSteps.All.Where(x => x != PipelineSteps.Start))
        {
            await SetStepAsync(deployment, steps, step, StepStatuses.Skipped, ct);
        }

        await SetStepAsync(deployment, steps, PipelineSteps.Start, StepStatuses.Running, ct);
        deployment.Status = DeploymentStatuses.Deploying;
        await db.SaveChangesAsync(ct);
        var result = pluginTargets is null ? null : await pluginTargets.DeployAsync(new PluginDeployRequest(deployment.TenantId, deployment.ProjectId, deployment.Id,
            environment.Id, environment.Kind, deployment.TargetId!, deployment.RefType, deployment.RefName, deployment.Commit, deployment.RollbackOf is not null, deployment.TriggeredBy), ct);
        if (result is null)
        {
            await FailAsync(deployment, steps, PipelineSteps.Start, "plugin_target_missing", "No enabled plugin provides this deploy target.", ct);
            return;
        }

        foreach (var line in result.Log)
        {
            await station.AppendAsync(deployment, PipelineSteps.Start, "stdout", line, ct);
        }

        if (!result.Succeeded)
        {
            await FailAsync(deployment, steps, PipelineSteps.Start, "plugin_target_failed", result.Error ?? "The deploy target failed.", ct);
            return;
        }

        await SetStepAsync(deployment, steps, PipelineSteps.Start, StepStatuses.Succeeded, ct);
        var previous = environment.CurrentDeploymentId is null ? null : await db.Deployments.SingleOrDefaultAsync(x => x.Id == environment.CurrentDeploymentId, ct);
        if (previous is not null && previous.Id != deployment.Id)
        {
            previous.Status = deployment.RollbackOf is null ? DeploymentStatuses.Superseded : DeploymentStatuses.RolledBack;
        }

        deployment.Status = DeploymentStatuses.Live;
        deployment.Url = result.Url ?? environment.Url;
        deployment.FinishedAt = clock.GetUtcNow();
        deployment.LeaseUntil = null;
        environment.CurrentDeploymentId = deployment.Id;
        environment.UpdatedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    private static readonly string[] AppSteps = [PipelineSteps.Install, PipelineSteps.Build, PipelineSteps.Migrate, PipelineSteps.Start, PipelineSteps.HealthCheck];

    internal static AppPlan BuildPlan(DeployApp app, string? manifest, bool test)
    {
        if (!ProductionProfiles.SafeName(app.Name) || !ProductionProfiles.SafePath(app.Path))
        {
            throw new StepFailedException("invalid_app_target", "Use a lowercase Compose app name and a repository-relative app path.");
        }

        var plan = ProductionProfiles.For(app, AihubYamlReader.ReadApp(manifest, app.Name), test)
            ?? throw new StepFailedException("unsupported_stack", $"{app.Name} has no production profile for {app.StackId ?? "unknown"}.");
        if (plan.ContainerPort is < 1 or > 65535 || plan.HealthPath.Any(char.IsWhiteSpace))
        {
            throw new StepFailedException("invalid_app_health", $"Set a valid container port and health path for {app.Name}.");
        }
        return plan;
    }

    private async Task WriteReleaseAsync(DeploymentRow deployment, EnvironmentRow environment, string runner, string releaseId,
        ReleasePlan release, IReadOnlyList<ReleaseDatabase> databases, CancellationToken ct)
    {
        var folder = DeployNames.Release(releaseId);
        var values = await variables.ValuesAsync(deployment.TenantId, deployment.ProjectId, EnvKinds.VariableSet(environment.Kind), ct);
        await RunChecked(deployment, runner, PipelineSteps.Checkout, ProductionScripts.EnsureNetwork(environment.Id), ct);
        foreach (var app in release.Apps)
        {
            await WriteEnvAsync(deployment, runner, folder + "/" + ReleaseFiles.AppEnv(app.Name),
                ReleaseFiles.AppEnvironment(values, app.Port, environment.Kind), ct);
        }

        await station.WriteAsync(deployment, runner, environment.Id, folder + "/" + DeployNames.ComposeFile,
            ReleaseFiles.Compose(release, environment.Id, releaseId), ct);
        await station.WriteAsync(deployment, runner, environment.Id, folder + "/" + ReleaseFiles.GatewayConfig, ReleaseFiles.Gateway(release, releaseId), ct);

        if (databases.Count > 0)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var database in databases)
            {
                if (!ProductionProfiles.SafeName(database.Name) || !names.Add(database.Name) || release.Apps.Any(x => x.Name == database.Name))
                {
                    throw new StepFailedException("invalid_database_name", "Use a unique Compose service name for each database.");
                }

                var missing = ReleaseFiles.RequiredDatabaseKeys(database.Kind).Where(key => string.IsNullOrWhiteSpace(values.GetValueOrDefault(key))).ToList();
                if (missing.Count != 0)
                {
                    throw new StepFailedException("missing_database_variables", $"{database.Name} needs {string.Join(", ", missing)}.");
                }
                await WriteEnvAsync(deployment, runner, ReleaseFiles.DbEnv(database.Name), ReleaseFiles.DatabaseEnvironment(database, values), ct);
            }

            await station.WriteAsync(deployment, runner, environment.Id, ReleaseFiles.DatabaseCompose, ReleaseFiles.DatabaseComposeFile(databases, environment.Id), ct);
            await RunChecked(deployment, runner, PipelineSteps.Checkout, ProductionScripts.Databases(environment.Id), ct);
        }

        await station.WriteAsync(deployment, runner, environment.Id, folder + "/" + ReleaseFiles.Metadata, Json.Write(release), ct);
    }

    private async Task WriteEnvAsync(DeploymentRow deployment, string runner, string path, string content, CancellationToken ct)
    {
        var result = await station.RunAsync(deployment, runner, deployment.EnvironmentId, PipelineSteps.Checkout, ProductionScripts.WriteEnv(path),
            TimeSpan.FromSeconds(60), content, ct);
        if (result.ExitCode != 0)
        {
            throw new StepFailedException("env_failed", "The environment file could not be written.");
        }
    }

    private async Task<ExecResult> RunChecked(DeploymentRow deployment, string runner, string step, string command, CancellationToken ct)
    {
        var phase = step.Split('/')[0];
        var timeout = TimeSpan.FromSeconds(phase is PipelineSteps.Install or PipelineSteps.Build or PipelineSteps.Migrate
            ? options.Value.BuildTimeoutSeconds : options.Value.StepTimeoutSeconds);
        var result = await station.RunAsync(deployment, runner, deployment.EnvironmentId, step, command, timeout, ct: ct);
        if (result.ExitCode != 0)
        {
            throw new StepFailedException("step_failed", $"{step} exited with code {result.ExitCode}.");
        }
        return result;
    }

    private async Task<bool> CleanupAsync(DeploymentRow deployment, string runner, string environmentId, string releaseId, bool remove)
    {
        try
        {
            var result = await station.RunAsync(deployment, runner, environmentId, PipelineSteps.SwitchTraffic,
                remove ? ProductionScripts.Remove(environmentId, releaseId) : ProductionScripts.Down(environmentId, releaseId),
                TimeSpan.FromSeconds(60));
            return result.ExitCode == 0;
        }
        catch (StepFailedException)
        {
            return false;
        }
    }

    private async Task SetStepAsync(DeploymentRow deployment, List<DeployStepView> steps, string name, string status, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var index = steps.FindIndex(x => x.Name == name);
        var step = index >= 0 ? steps[index] : new DeployStepView(name, StepStatuses.Pending, null, null, null);
        step = status switch
        {
            StepStatuses.Running => step with { Status = status, StartedAt = now },
            StepStatuses.Skipped => step with { Status = status },
            _ => step with { Status = status, StartedAt = step.StartedAt ?? now, FinishedAt = now },
        };
        if (index >= 0)
        {
            steps[index] = step;
        }
        else
        {
            steps.Add(step);
        }

        deployment.StepsJson = Json.Write(steps);
        deployment.LeaseUntil = now.AddSeconds(options.Value.LeaseSeconds);
        await db.SaveChangesAsync(ct);
    }

    private async Task FinishLiveAsync(DeploymentRow deployment, EnvironmentRow environment, string runner, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var previous = environment.CurrentDeploymentId is null ? null : await db.Deployments.SingleOrDefaultAsync(x => x.Id == environment.CurrentDeploymentId, ct);
        if (previous is not null && previous.Id != deployment.Id)
        {
            previous.Status = deployment.RollbackOf is null ? DeploymentStatuses.Superseded : DeploymentStatuses.RolledBack;
        }

        deployment.Status = DeploymentStatuses.Live;
        deployment.Url = environment.Url ?? $"http://localhost:{environment.Port}";
        deployment.FinishedAt = now;
        deployment.LeaseUntil = null;
        deployment.ReleaseKept = deployment.Mode == "full";
        environment.CurrentDeploymentId = deployment.Id;
        environment.UpdatedAt = now;
        await db.SaveChangesAsync(ct);
        await PruneAsync(deployment, environment, runner, ct);
    }

    private async Task PruneAsync(DeploymentRow deployment, EnvironmentRow environment, string runner, CancellationToken ct)
    {
        var rows = await db.Deployments.Where(x => x.EnvironmentId == environment.Id && x.ReleaseKept).ToListAsync(ct);
        var currentRelease = deployment.Mode == "instant" ? deployment.RollbackOf : deployment.Id;
        var history = rows.Select(x => new HistoryEntry(x.Id, x.Status, x.CreatedAt, x.ReleaseKept, x.Commit)).ToList();
        var remove = RollbackPlanner.Prune(history, currentRelease);
        if (remove.Count == 0)
        {
            return;
        }

        foreach (var row in rows.Where(x => remove.Contains(x.Id)))
        {
            if (await CleanupAsync(deployment, runner, environment.Id, row.Id, remove: true))
            {
                row.ReleaseKept = false;
            }
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task FailAsync(DeploymentRow deployment, List<DeployStepView> steps, string step, string code, string message, CancellationToken ct)
    {
        await SetStepAsync(deployment, steps, step, StepStatuses.Failed, ct);
        if (step.Contains('/', StringComparison.Ordinal))
        {
            await SetStepAsync(deployment, steps, step.Split('/')[0], StepStatuses.Failed, ct);
        }
        deployment.Status = DeploymentStatuses.Failed;
        message = $"{code}: {message}";
        deployment.Error = message.Length <= 1000 ? message : message[..1000];
        deployment.FinishedAt = clock.GetUtcNow();
        deployment.LeaseUntil = null;
        await station.AppendAsync(deployment, step, "stderr", "Deployment failed: " + deployment.Error, ct);
        await db.SaveChangesAsync(ct);
    }
}
