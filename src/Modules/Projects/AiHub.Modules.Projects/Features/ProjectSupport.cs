using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Projects.Runtime;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Features;

internal static class ProjectRoutes
{
    public const string Collection = "/projects";
    public const string Id = "project_id";
    public const string Item = Collection + "/{" + Id + "}";
    public const string Runtime = Item + "/runtime";
    public const string RuntimeActions = Runtime + "/actions";
    public const string RuntimeLogs = Runtime + "/logs";
    public const string Detection = Item + "/detection";
    public const string DetectionServices = Detection + "/services";
    public const string DetectionAiSetup = Detection + "/ai-setup";
    public const string DetectionAiSetupRun = DetectionAiSetup + "/{task_id}";

    public static ValueTask<ResourceRef?> ResourceAsync(EndpointFilterInvocationContext context) =>
        ValueTask.FromResult<ResourceRef?>(new ResourceRef(ProjectPermissions.Resource, (string)context.HttpContext.GetRouteValue(Id)!));
}

/// <summary>Who is calling and which project rows they may touch.</summary>
internal sealed class ProjectScope(ICurrentTenant tenant, ICurrentUser user, ProjectsDbContext db, ITaskOwnership tasks)
{
    public async Task<Subject> CallerAsync(CancellationToken ct) =>
        Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);

    public Task<bool> CanSeePreviewTaskAsync(Subject caller, ProjectRow row, CancellationToken ct) =>
        row.PreviewTaskId is { } id ? tasks.IsOwnerAsync(caller, id, ct) : Task.FromResult(false);

    public async Task<ProjectRow> GetAsync(string id, CancellationToken ct) =>
        await GetAsync(await CallerAsync(ct), id, ct);

    public async Task<ProjectRow> GetAsync(Subject caller, string id, CancellationToken ct) =>
        await db.Projects.SingleOrDefaultAsync(x => x.TenantId == caller.TenantId && x.Id == id && x.ArchivedAt == null, ct)
        ?? throw Problems.NotFound("Project not found");
}

internal sealed record ProjectRepoView(string Vcs, string? Url, string? DefaultBranch, string? Mirror, string? WorktreeId);

internal sealed record ReadinessActionView(string Label, string Method, string Href);

internal sealed record ReadinessStepView(string Step, string Status, string? Message, ReadinessActionView? Action);

/// <summary>
/// OpenAPI <c>ProjectRuntime</c> plus additive fields: <c>preview_url</c>, per-service <c>services</c> (state and the last log lines
/// of a crashed one), a human <c>message</c> and the memory estimate. <c>state</c> may also be <c>crashed</c>.
/// </summary>
internal sealed record ProjectRuntimeView(
    string ProjectId, string ServerId, string? VpsId, string? ArtifactTargetPath, ArtifactTextRewrite? ArtifactTextRewrite, string? PreviewAddress, int Port, int? RamLimitMb, string? SleepAfter, string State, DateTimeOffset? LastActiveAt, long? MemUsedBytes,
    string? PreviewUrl, IReadOnlyList<ServiceStatus> Services, string? Message, string? ErrorCode, int? MemEstimateMb,
    string? PreviewRef, string? FollowingTaskId, string? PreviewTaskId, string? PreviewBaseRef, bool PreviewCanSwitch, string TaskPreviewDb);

internal sealed record ProjectView(
    string Id,
    string Name,
    ProjectRepoView Repo,
    IReadOnlyDictionary<string, object>? Profile,
    string ProfileStatus,
    IReadOnlyList<ReadinessStepView> Readiness,
    string Engine,
    ProjectRuntimeView Runtime,
    IReadOnlyList<ServiceDto> Services,
    string? PreviewUrl,
    DateTimeOffset CreatedAt)
{
    public static ProjectView From(ProjectRow row, DetectionRow? detection, string? progress, IPreviewUrlProvider previews, bool includeTask = false)
    {
        var services = detection is null ? [] : ServicesOf(detection);
        var hasProfile = detection is { Status: DetectionStatuses.Done or DetectionStatuses.NeedsInput } && services.Count > 0;
        return new ProjectView(
            row.Id, row.Name, RepoOf(row), hasProfile ? AihubYaml.Document(row.Name, services) : null, row.ProfileStatus,
            [ReadinessOf(row, progress)], row.Engine, RuntimeOf(row, previews, includeTask), services, previews.UrlFor(row), row.CreatedAt);
    }

    public static ProjectRuntimeView RuntimeOf(ProjectRow row, IPreviewUrlProvider previews, bool includeTask = false)
    {
        var detail = RuntimeDetail.Parse(row.RuntimeDetailJson);
        return new ProjectRuntimeView(row.Id, row.RunnerId, row.VpsId, row.ArtifactTargetPath, ArtifactTextRewrite.Load(row.ArtifactTextRewriteJson), row.PreviewAddress, previews.PortFor(row), row.RamLimitMb, row.SleepAfter, row.RuntimeState, row.LastActiveAt,
            detail.MemUsedBytes, previews.UrlFor(row), detail.Services, detail.Message, detail.ErrorCode, detail.MemEstimateMb,
            includeTask || row.PreviewTaskId is null ? row.PreviewRef ?? row.DefaultBranch : row.PreviewBaseRef ?? row.DefaultBranch,
            includeTask && row.PreviewRef != row.PreviewBaseRef ? row.PreviewTaskId : null,
            includeTask ? row.PreviewTaskId : null, row.PreviewBaseRef ?? row.DefaultBranch, includeTask && row.PreviewCanSwitch, row.TaskPreviewDb);
    }

    public static IReadOnlyList<ServiceDto> ServicesOf(DetectionRow detection) =>
        JsonSerializer.Deserialize<List<ServiceDto>>(detection.ServicesJson, DetectionJson.Options) ?? [];

    private static ProjectRepoView RepoOf(ProjectRow row)
    {
        var vcs = row.Engine == VcsEngines.ChronoVcs ? "chronovcs" : SourceRules.Host(row.SourceUrl)?.Contains("gitlab", StringComparison.Ordinal) == true ? "gitlab" : "github";
        return new ProjectRepoView(vcs, row.SourceUrl, row.DefaultBranch, null, row.Status == ProjectStatuses.Ready ? row.Id : null);
    }

    private static ReadinessStepView ReadinessOf(ProjectRow row, string? progress) => row.Status switch
    {
        ProjectStatuses.Ready => new ReadinessStepView("code", "ready", row.DefaultBranch is null ? "Code is on the server" : $"Code is on the server ({row.DefaultBranch})", null),
        ProjectStatuses.Failed when row.ProvisionErrorCode is not null =>
            new ReadinessStepView("code", "error", row.StatusMessage,
                new ReadinessActionView("Add repository access", "GET", RepositoryAccessProblems.Settings)),
        ProjectStatuses.Failed => new ReadinessStepView("code", "error", row.StatusMessage ?? "Setting up the code failed",
            new ReadinessActionView("Scan again", "POST", $"/projects/{row.Id}/detection")),
        _ => new ReadinessStepView("code", "running", progress ?? (row.Status == ProjectStatuses.Cloning ? "Cloning the repository" : "Scanning for services"), null),
    };
}

internal sealed record DetectionActionView(string Label, string Method, string Href);

internal sealed record DetectionView(
    string ProjectId,
    string Status,
    double Confidence,
    IReadOnlyList<ServiceDto> Services,
    IReadOnlyList<DetectionLogLine> Log,
    IReadOnlyList<DetectionQuestion> Questions,
    IReadOnlyList<DetectionActionView> Actions,
    DateTimeOffset? ScannedAt)
{
    public static ServiceDto WithDefaults(ServiceDto service)
    {
        var profile = service.Kind == ServiceKinds.App ? StackProfiles.For(service.StackId, service.Runtime) : null;
        return profile is null ? service : service with
        {
            DefaultCommands = new() { ["install"] = profile.Install, ["run"] = profile.Dev },
        };
    }

    public static DetectionView From(string projectId, DetectionRow? row)
    {
        if (row is null)
        {
            return new DetectionView(projectId, DetectionStatuses.Scanning, 0, [], [], [], [], null);
        }

        var questions = JsonSerializer.Deserialize<List<DetectionQuestion>>(row.QuestionsJson, DetectionJson.Options) ?? [];
        var actions = row.Status is DetectionStatuses.NeedsInput or DetectionStatuses.Failed
            ? [new DetectionActionView("Let AI set it up", "POST", $"/projects/{projectId}/detection/ai-setup")]
            : new List<DetectionActionView>();
        var services = ProjectView.ServicesOf(row).Select(WithDefaults).ToArray();
        return new DetectionView(projectId, row.Status, row.Confidence, services,
            JsonSerializer.Deserialize<List<DetectionLogLine>>(row.LogJson, DetectionJson.Options) ?? [], questions, actions, row.ScannedAt);
    }
}

/// <summary>Reads the newest log line of the clone job, so the UI can show progress while cloning.</summary>
internal sealed class ProjectProgress(StationClient station, ICurrentTenant tenant)
{
    public async Task<string?> LastLineAsync(ProjectRow row, CancellationToken ct)
    {
        if (row.Status != ProjectStatuses.Cloning || row.CloneJobId is null)
        {
            return null;
        }

        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var events = await station.EventsAsync(tenantId, row.CloneJobId, ct);
        foreach (var jobEvent in events.Reverse())
        {
            if (Line(jobEvent.Payload) is { Length: > 0 } line)
            {
                return line.Length > 200 ? line[..200] : line;
            }
        }

        return null;
    }

    private static string? Line(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var source = payload.TryGetProperty("event", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : payload;
        foreach (var name in new[] { "line", "message", "text" })
        {
            if (source.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString()?.Trim();
            }
        }

        return null;
    }
}
