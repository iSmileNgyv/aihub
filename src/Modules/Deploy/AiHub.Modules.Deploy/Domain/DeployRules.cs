namespace AiHub.Modules.Deploy.Domain;

/// <summary>Everything the pre-check rules need to know, gathered by the caller (no I/O in the rules).</summary>
internal sealed record PrecheckInput(
    string Kind,
    bool Protected,
    IReadOnlyCollection<string> PreChecks,
    bool SourceExists,
    string? SourceLabel,
    bool HasApp,
    string? Stack,
    bool StackSupported,
    bool TestsDefined,
    IReadOnlyCollection<string> RequiredVariables,
    IReadOnlyCollection<string> TargetVariables,
    string? MigrateCommand,
    bool MigrationFilesFound,
    bool ServerOnline,
    int? PortConflictWith,
    bool CanApprove);

internal static class PrecheckRules
{
    public static IReadOnlyList<DeployCheck> Evaluate(PrecheckInput input)
    {
        var checks = new List<DeployCheck>
        {
            input.SourceExists
                ? new(CheckNames.Source, CheckStatuses.Passed, $"Deploying {input.SourceLabel}", true)
                : new(CheckNames.Source, CheckStatuses.Failed, "The branch, tag or release was not found in the repository", true),
        };
        var enabled = input.PreChecks.Select(x => CheckNames.FromYaml.GetValueOrDefault(x, x)).ToHashSet();
        if (enabled.Contains(CheckNames.Build))
        {
            checks.Add(!input.HasApp
                ? new(CheckNames.Build, CheckStatuses.Failed, "The project has no app to deploy. Scan the project first.", true)
                : input.StackSupported
                    ? new(CheckNames.Build, CheckStatuses.Passed, $"{input.Stack} builds into a production release", true)
                    : new(CheckNames.Build, CheckStatuses.Failed, $"There is no production profile for the {input.Stack ?? "unknown"} stack yet", true));
        }

        if (enabled.Contains(CheckNames.Tests))
        {
            checks.Add(input.TestsDefined
                ? new(CheckNames.Tests, CheckStatuses.Passed, "Tests are defined and run in the pipeline after install", true)
                : new(CheckNames.Tests, CheckStatuses.Skipped, "No tests are defined", false));
        }

        if (enabled.Contains(CheckNames.Lint))
        {
            checks.Add(new(CheckNames.Lint, CheckStatuses.Skipped, "Lint is not part of the deploy pipeline yet", false));
        }

        if (enabled.Contains(CheckNames.Secrets))
        {
            var missing = input.RequiredVariables.Except(input.TargetVariables, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            checks.Add(missing.Count > 0
                ? new(CheckNames.Secrets, CheckStatuses.Failed, $"Missing in {input.Kind}: {string.Join(", ", missing)}", true)
                : new(CheckNames.Secrets, CheckStatuses.Passed,
                    input.RequiredVariables.Count == 0 ? "No variables are required" : $"All {input.RequiredVariables.Count} required variables are set", true));
        }

        if (enabled.Contains(CheckNames.Migrations))
        {
            checks.Add(!string.IsNullOrWhiteSpace(input.MigrateCommand)
                ? new(CheckNames.Migrations, CheckStatuses.Passed, "Runs the migrate command before the new release starts", false)
                : input.MigrationFilesFound
                    ? new(CheckNames.Migrations, CheckStatuses.Warning, "Migration files exist but aihub.yaml has no migrate command. Apply schema changes by hand.", false)
                    : new(CheckNames.Migrations, CheckStatuses.Skipped, "No migrations detected", false));
        }

        if (enabled.Contains(CheckNames.Health))
        {
            checks.Add(!input.ServerOnline
                ? new(CheckNames.Health, CheckStatuses.Failed, "The target server is offline", true)
                : input.PortConflictWith is { } port
                    ? new(CheckNames.Health, CheckStatuses.Failed, $"Port {port} is already used by another environment on this server", true)
                    : new(CheckNames.Health, CheckStatuses.Passed, "The target server is online and the port is free", true));
        }

        if (ProductionGate.RequiresApproval(input.Kind, input.Protected))
        {
            checks.Add(input.CanApprove
                ? new(CheckNames.Approval, CheckStatuses.Passed, "You can approve deploys to this environment", true)
                : new(CheckNames.Approval, CheckStatuses.Failed, "An owner has to approve deploys to this environment", true));
        }

        return checks;
    }

    public static bool Ok(IReadOnlyList<DeployCheck> checks) => !checks.Any(x => x.Blocking && x.Status == CheckStatuses.Failed);
}

internal sealed record GateResult(bool Allowed, string? Code, string? Reason);

/// <summary>Deploying to production (or to any protected environment) needs an owner's approval and checks that are all green.</summary>
internal static class ProductionGate
{
    public static bool RequiresApproval(string kind, bool isProtected) => kind == EnvKinds.Production || isProtected;

    public static GateResult Evaluate(string kind, bool isProtected, bool canApprove, IReadOnlyList<DeployCheck> checks)
    {
        if (RequiresApproval(kind, isProtected) && !canApprove)
        {
            return new GateResult(false, "approval_required", "An owner has to approve deploys to this environment.");
        }

        var failed = checks.FirstOrDefault(x => x.Blocking && x.Status == CheckStatuses.Failed);
        if (failed is not null)
        {
            return new GateResult(false, failed.Code ?? "checks_failed", $"{failed.Name}: {failed.Message}");
        }

        if (kind == EnvKinds.Production)
        {
            var notGreen = checks.FirstOrDefault(x => x.Status is CheckStatuses.Failed or CheckStatuses.Warning);
            if (notGreen is not null)
            {
                return new GateResult(false, "checks_not_green", $"{notGreen.Name}: {notGreen.Message}");
            }
        }

        return new GateResult(true, null, null);
    }
}

internal sealed record HistoryEntry(string Id, string Status, DateTimeOffset CreatedAt, bool ReleaseKept, string? Commit);

internal sealed record RollbackTarget(string Id, bool Instant, string? Commit, DateTimeOffset CreatedAt);

internal static class RollbackPlanner
{
    public const int KeepReleases = 3;

    private static readonly string[] WentLive = [Contracts.DeploymentStatuses.Live, Contracts.DeploymentStatuses.Superseded, Contracts.DeploymentStatuses.RolledBack];

    public static bool WasLive(string status) => WentLive.Contains(status);

    /// <summary>Earlier deployments that went live, newest first. A kept release directory means an instant switch, otherwise a rebuild of the same commit.</summary>
    public static IReadOnlyList<RollbackTarget> Targets(IEnumerable<HistoryEntry> history, string? currentId) =>
        history.Where(x => x.Id != currentId && WasLive(x.Status)).OrderByDescending(x => x.CreatedAt)
            .Select(x => new RollbackTarget(x.Id, x.ReleaseKept, x.Commit, x.CreatedAt)).ToList();

    public static RollbackTarget? Pick(IEnumerable<HistoryEntry> history, string? currentId, string targetId) =>
        Targets(history, currentId).FirstOrDefault(x => x.Id == targetId);

    /// <summary>Release directories to remove: everything kept beyond the newest <paramref name="keep"/> (the current release always stays).</summary>
    public static IReadOnlyList<string> Prune(IEnumerable<HistoryEntry> history, string? currentId, int keep = KeepReleases)
    {
        var kept = history.Where(x => x.ReleaseKept).OrderByDescending(x => x.CreatedAt).ToList();
        var keepIds = kept.Where(x => x.Id == currentId).Select(x => x.Id)
            .Concat(kept.Where(x => x.Id != currentId).Take(Math.Max(0, keep - (kept.Any(x => x.Id == currentId) ? 1 : 0))).Select(x => x.Id)).ToHashSet();
        return kept.Where(x => !keepIds.Contains(x.Id)).Select(x => x.Id).ToList();
    }
}

internal static class PortRules
{
    public const int Min = 1024;
    public const int Max = 65535;

    public static bool Valid(int port) => port is >= Min and <= Max;
}
