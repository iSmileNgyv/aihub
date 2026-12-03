using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;

namespace AiHub.Modules.Deploy.Features;

/// <summary>OpenAPI <c>Environment</c> plus the additive fields <c>port</c>, <c>health_path</c>, <c>auto_deploy</c>, <c>pre_checks</c>, <c>pipeline</c>, <c>current_deployment</c>.</summary>
internal sealed record EnvironmentTarget(string Id, string Label);

internal sealed record EnvironmentView(
    string Id, string ProjectId, string Name, string Kind, string? TargetId, string? ServerId, string? Url, int Port, string HealthPath, bool AutoDeploy,
    bool Protected, DeploySourceView? DefaultSource, string? CurrentDeploymentId, IReadOnlyList<string> PreChecks, IReadOnlyList<string> Pipeline,
    DeploymentView? CurrentDeployment)
{
    public static EnvironmentView From(EnvironmentRow row, DeploymentRow? current) => new(
        row.Id, row.ProjectId, row.Name, row.Kind, row.TargetId, row.ServerId, row.Url ?? $"http://localhost:{row.Port}", row.Port, row.HealthPath, row.AutoDeploy,
        row.Protected, row.DefaultSourceType is null || row.DefaultSourceName is null ? null : new DeploySourceView(row.DefaultSourceType, row.DefaultSourceName),
        row.CurrentDeploymentId, Json.Read<List<string>>(row.PreChecksJson, []), Json.Read<List<string>>(row.PipelineJson, []),
        current is null ? null : DeploymentView.From(current));
}

internal sealed record DeploymentView(
    string Id, string ProjectId, string Kind, string Status, string Ref, string? Commit, string? Url, string? TargetId, string? TaskId, string EnvironmentId,
    DeploySourceView Source, IReadOnlyList<DeployStepView> Steps, IReadOnlyList<DeployCheck> Checks, string? RollbackOf, string TriggeredBy, string? Error,
    DateTimeOffset CreatedAt, DateTimeOffset? FinishedAt, string Trigger, string Mode, bool ReleaseKept)
{
    public static DeploymentView From(DeploymentRow row) => new(
        row.Id, row.ProjectId, row.Kind, row.Status, row.RefName, row.Commit, row.Url, row.TargetId, null, row.EnvironmentId,
        new DeploySourceView(row.RefType, row.RefName), Json.Read<List<DeployStepView>>(row.StepsJson, []), Json.Read<List<DeployCheck>>(row.ChecksJson, []),
        row.RollbackOf, row.TriggeredBy, row.Error, row.CreatedAt, row.FinishedAt, row.Trigger, row.Mode, row.ReleaseKept);
}

internal sealed record DeployPrecheckView(bool Ok, DeploySourceView Source, string? Commit, IReadOnlyList<DeployCheck> Checks, IReadOnlyList<DeployActionView> Actions);

internal sealed record DeployActionView(string Label, string Method, string Href);

internal sealed record RollbackTargetView(string Id, string? Commit, string Ref, DateTimeOffset CreatedAt, bool Instant);

internal sealed record EnvironmentInput(
    string? Id, string? Name, string? Kind, string? ServerId, string? Url, int? Port, string? HealthPath, bool? AutoDeploy, bool? Protected,
    DeploySourceView? DefaultSource, List<string>? PreChecks, List<string>? Pipeline)
{
    private readonly string? targetId;

    public string? TargetId
    {
        get => targetId;
        init
        {
            targetId = value;
            HasTargetId = true;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasTargetId { get; private init; }
}

internal sealed record DeployRequestInput(string? Kind, string? EnvironmentId, DeploySourceView? Source, string? Ref, string? TargetId);
