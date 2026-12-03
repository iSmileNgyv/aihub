using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiHub.Modules.Deploy.Domain;

internal static class EnvKinds
{
    public const string Preview = "preview";
    public const string Staging = "staging";
    public const string Production = "production";
    public static readonly string[] All = [Preview, Staging, Production];

    /// <summary>The name used for the environment's variables in the Projects module (<c>staging</c> or <c>production</c>).</summary>
    public static string VariableSet(string kind) => kind switch { Production => "production", Staging => "staging", _ => "staging" };
}

internal static class PipelineSteps
{
    public const string Checkout = "checkout";
    public const string Install = "install";
    public const string Build = "build";
    public const string Migrate = "migrate";
    public const string Start = "start";
    public const string HealthCheck = "health_check";
    public const string SwitchTraffic = "switch_traffic";

    public static readonly string[] All = [Checkout, Install, Build, Migrate, Start, HealthCheck, SwitchTraffic];

    /// <summary>Steps an environment cannot leave out (a deploy without them would not run anything).</summary>
    public static readonly string[] Mandatory = [Checkout, Build, Start, HealthCheck, SwitchTraffic];

    /// <summary>Steps up to and including <c>migrate</c> report the deployment as <c>building</c>, the rest as <c>deploying</c>.</summary>
    public static bool IsBuildPhase(string step) => step is Checkout or Install or Build or Migrate;
}

internal static class StepStatuses
{
    public const string Pending = "pending";
    public const string Running = "running";
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

internal static class CheckNames
{
    public const string Source = "source";
    public const string Build = "build";
    public const string Tests = "tests";
    public const string Lint = "lint";
    public const string Secrets = "secrets";
    public const string Migrations = "migrations";
    public const string Health = "health";
    public const string Approval = "approval";

    /// <summary>The <c>pre_checks</c> names of <c>aihub.yaml</c> and the check each one runs.</summary>
    public static readonly IReadOnlyDictionary<string, string> FromYaml = new Dictionary<string, string>
    {
        ["build"] = Build, ["test"] = Tests, ["lint"] = Lint, ["secrets"] = Secrets, ["migrations"] = Migrations, ["health"] = Health,
    };

    public static readonly string[] DefaultPreChecks = ["build", "secrets", "migrations", "health"];
}

internal static class CheckStatuses
{
    public const string Passed = "passed";
    public const string Warning = "warning";
    public const string Failed = "failed";
    public const string Skipped = "skipped";
}

internal sealed record DeployCheck(string Name, string Status, string Message, bool Blocking, [property: System.Text.Json.Serialization.JsonIgnore] string? Code = null);

internal sealed record DeploySourceView(string Type, string Name);

internal sealed record DeployStepView(string Name, string Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt, string? LogBlobId);

internal static class SourceTypes
{
    public const string Branch = "branch";
    public const string Release = "release";
    public const string Tag = "tag";
    public const string Commit = "commit";
    public static readonly string[] All = [Branch, Release, Tag, Commit];
}

internal static partial class SourceRules
{
    public static bool IsValid(string type, string name) => type switch
    {
        SourceTypes.Branch or SourceTypes.Tag or SourceTypes.Release =>
            name.Length is > 0 and <= 200 && RefName().IsMatch(name) && !name.Contains("..", StringComparison.Ordinal) && !name.EndsWith('/') && !name.EndsWith(".lock", StringComparison.Ordinal),
        SourceTypes.Commit => CommitId().IsMatch(name),
        _ => false,
    };

    /// <summary>The fully qualified revision to resolve inside the repository (never user text that could be read as an option).</summary>
    public static string Revision(string type, string name) => type switch
    {
        SourceTypes.Branch => "refs/heads/" + name,
        SourceTypes.Tag or SourceTypes.Release => "refs/tags/" + name,
        _ => name,
    };

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._/@+\-]*$")]
    private static partial Regex RefName();

    [GeneratedRegex(@"^[0-9a-fA-F]{7,64}$")]
    private static partial Regex CommitId();
}

internal static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Read<T>(string json, T fallback) => string.IsNullOrWhiteSpace(json) ? fallback : JsonSerializer.Deserialize<T>(json, Options) ?? fallback;
}
