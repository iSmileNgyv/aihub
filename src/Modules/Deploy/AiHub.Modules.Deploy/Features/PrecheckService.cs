using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Deploy.Pipeline;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Runners.Contracts;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Deploy.Features;

internal sealed record PrecheckResult(IReadOnlyList<DeployCheck> Checks, string? Commit, bool CanApprove, ReleaseSource? Release = null);

internal sealed class PrecheckService(
    DeployDbContext db, DeployScope scope, IRepoRefs refs, IRunnerDirectory runners, IRunnerJobDispatcher dispatcher, IProjectEnvironment variables)
{
    public async Task<PrecheckResult> RunAsync(Subject caller, ProjectDeployInfo info, EnvironmentRow environment, DeploySourceView source, bool? canApprove, CancellationToken ct, string? targetId = null)
    {
        var approve = canApprove ?? await scope.CanAsync(caller, ProjectPermissions.DeployApprove, info.Id, ct);
        if (info.VcsEngine != "git")
        {
            return new PrecheckResult([new DeployCheck(CheckNames.Source, CheckStatuses.Failed, "Deploys need a git project for now", true)], null, approve);
        }

        var all = await refs.ListAsync(caller.TenantId, info.Id, ct);
        var exists = source.Type switch
        {
            SourceTypes.Branch => all.Branches.Any(x => x.Name == source.Name),
            SourceTypes.Tag or SourceTypes.Release => all.Tags.Contains(source.Name),
            _ => true,
        };
        var delegated = (targetId ?? environment.TargetId)?.StartsWith(Plugins.Contracts.IPluginDeployTargets.Prefix, StringComparison.Ordinal) == true;
        var apps = delegated ? [] : Apps.Select(info, targetId ?? environment.TargetId);
        var plans = new List<AppPlan>();
        var failures = new List<DeployCheck>();
        string? commit = null;
        string? manifest = null;
        string? probe = null;

        if (exists)
        {
            var revision = SourceRules.Revision(source.Type, source.Name);
            var sourceOutput = await ProbeAsync(caller.TenantId, info, ProductionScripts.ReadManifest(info.WorktreeId, revision), ct, fullOutput: true);
            var sourceLines = sourceOutput?.Split('\n', StringSplitOptions.TrimEntries) ?? [];
            var resolved = CommitOf(sourceLines);
            var encoded = string.Concat(sourceLines.Where(line => line.StartsWith(ProductionScripts.ManifestMarker, StringComparison.Ordinal))
                .Select(line => line[ProductionScripts.ManifestMarker.Length..]));
            if (encoded.Length > 0)
            {
                manifest = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            }
            foreach (var app in apps)
            {
                try
                {
                    plans.Add(PipelineRunner.BuildPlan(app, manifest, false));
                }
                catch (StepFailedException exception)
                {
                    failures.Add(BuildFailure(app.Name, exception.Code, exception.Message));
                }
            }

            probe = await ProbeAsync(caller.TenantId, info, ProductionScripts.CheckSource(info.WorktreeId, resolved ?? revision, plans), ct);
            if (probe is not null && probe.Contains("AIHUB_PROBE_DONE", StringComparison.Ordinal))
            {
                var lines = probe.Split('\n', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
                commit = CommitOf(lines);
                for (var i = 0; i < plans.Count; i++)
                {
                    var plan = plans[i];
                    if (lines.Contains($"AIHUB_PATH_{i}=missing"))
                    {
                        failures.Add(BuildFailure(plan.Name, "missing_app_path", $"Restore the app directory {plan.Path} in the source revision."));
                        continue;
                    }
                    failures.AddRange(plan.Checks.Where(check => lines.Contains($"AIHUB_CHECK_{i}={check.Code}"))
                        .Select(check => BuildFailure(plan.Name, check.Code, check.Action)));
                }
            }
            else
            {
                failures.Add(BuildFailure(null, "source_probe_failed", "Check that the selected revision exists and the source station is online."));
            }
        }

        var server = environment.ServerId ?? info.RunnerId;
        var online = (await runners.ListAsync(caller.TenantId, ct)).Any(x => x.Id == server && x.Online);
        var conflict = await db.Environments.AsNoTracking()
            .Where(x => x.TenantId == caller.TenantId && x.Id != environment.Id
                && (x.ServerId ?? string.Empty) == server && x.Port == environment.Port)
            .Select(x => (int?)x.Port).FirstOrDefaultAsync(ct);
        if (conflict is null && server == info.RunnerId && info.PreviewPort == environment.Port)
        {
            conflict = info.PreviewPort;
        }

        var required = await variables.NamesAsync(caller.TenantId, info.Id, ct);
        var target = await variables.NamesAsync(caller.TenantId, info.Id, EnvKinds.VariableSet(environment.Kind), ct);
        var databases = AihubYamlReader.ReadDatabases(manifest ?? await ReadDetectedManifestAsync(caller.TenantId, info, ct));
        var serviceNames = apps.Select(app => app.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var database in databases)
        {
            if (!ProductionProfiles.SafeName(database.Name) || !serviceNames.Add(database.Name))
            {
                failures.Add(BuildFailure(database.Name, "invalid_database_name", "Use a unique lowercase Compose service name for each database."));
            }
            var missing = ReleaseFiles.RequiredDatabaseKeys(database.Kind).Except(target, StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                failures.Add(new DeployCheck(CheckNames.Secrets, CheckStatuses.Failed,
                    $"{database.Name} needs {string.Join(", ", missing)} in the deploy variables.", true, "missing_database_variables"));
            }
        }

        var settings = Json.Read<List<string>>(environment.PreChecksJson, [.. CheckNames.DefaultPreChecks]);
        var input = new PrecheckInput(
            environment.Kind, environment.Protected, settings, exists,
            $"{source.Type} {source.Name}" + (commit is null ? string.Empty : $" @ {commit[..Math.Min(7, commit.Length)]}"), delegated || apps.Count > 0,
            string.Join(", ", apps.Select(x => x.StackId).Distinct()), failures.All(x => x.Name != CheckNames.Build),
            apps.Any(app => AihubYamlReader.ReadApp(manifest, app.Name)?.Commands.ContainsKey("test") == true),
            required, target, plans.Select(x => x.Migrate).FirstOrDefault(x => x is not null),
            probe?.Contains("AIHUB_MIGRATIONS=1", StringComparison.Ordinal) == true, online, conflict, approve);
        if (exists && !delegated && apps.Count == 0)
        {
            failures.Add(BuildFailure(null, "no_app", "Scan the project and select a deployable app."));
        }
        var checks = PrecheckRules.Evaluate(input).Where(check => check.Name != CheckNames.Build || failures.All(x => x.Name != CheckNames.Build));
        return new PrecheckResult([.. checks, .. failures], commit, approve, new ReleaseSource(apps, databases));
    }

    private static string? CommitOf(IEnumerable<string> lines) =>
        lines.Where(line => line.StartsWith("AIHUB_COMMIT=", StringComparison.Ordinal))
            .Select(line => line["AIHUB_COMMIT=".Length..])
            .FirstOrDefault(commit => SourceRules.IsValid(SourceTypes.Commit, commit));

    private static DeployCheck BuildFailure(string? app, string code, string message) =>
        new(CheckNames.Build, CheckStatuses.Failed, app is null ? message : $"{app}: {message}", true, code);

    private async Task<string?> ReadDetectedManifestAsync(string tenantId, ProjectDeployInfo info, CancellationToken ct)
    {
        try
        {
            var job = await dispatcher.DispatchAsync(new RunnerJobRequest(tenantId, info.RunnerId, "fs.read", JsonSerializer.SerializeToElement(new
            {
                worktree_id = info.WorktreeId, path = "aihub.yaml",
            }, Json.Options), Timeout: TimeSpan.FromSeconds(30)), ct);
            job = await dispatcher.WaitAsync(tenantId, job.Id, TimeSpan.FromSeconds(45), ct);
            return job.Status == RunnerJobStatus.Succeeded && job.Output is { ValueKind: JsonValueKind.Object } output
                && output.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }

    internal async Task<string?> ProbeAsync(string tenantId, ProjectDeployInfo info, string command, CancellationToken ct, bool fullOutput = false)
    {
        try
        {
            var job = await dispatcher.DispatchAsync(new RunnerJobRequest(tenantId, info.RunnerId, "exec.run", JsonSerializer.SerializeToElement(new
            {
                worktree_id = info.WorktreeId, command, timeout_s = 30,
            }, Json.Options), Timeout: TimeSpan.FromSeconds(30)), ct);
            job = await dispatcher.WaitAsync(tenantId, job.Id, TimeSpan.FromSeconds(45), ct);
            if (job.Status != RunnerJobStatus.Succeeded || job.Output is not { ValueKind: JsonValueKind.Object } output
                || (output.TryGetProperty("exit_code", out var status) && status.GetInt32() != 0))
            {
                return null;
            }

            var text = output.TryGetProperty("stdout_tail", out var tail) ? tail.GetString() : null;
            if (!fullOutput || text is null || text.StartsWith("AIHUB_COMMIT=", StringComparison.Ordinal))
            {
                return text;
            }

            var lines = new List<string>();
            long after = 0;
            while (true)
            {
                var events = await dispatcher.GetEventsAsync(tenantId, job.Id, after, ct);
                if (events.Count == 0)
                {
                    return string.Join('\n', lines);
                }

                foreach (var item in events)
                {
                    after = Math.Max(after, item.Seq);
                    if (item.Payload.TryGetProperty("event", out var payload) && payload.ValueKind == JsonValueKind.Object
                        && payload.TryGetProperty("stream", out var stream) && stream.GetString() == "stdout"
                        && payload.TryGetProperty("text", out var line) && line.ValueKind == JsonValueKind.String)
                    {
                        lines.Add(line.GetString()!);
                    }
                }
            }

        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return null;
        }
    }
}
