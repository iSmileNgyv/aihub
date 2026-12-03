using System.Text.Json;
using System.Text.RegularExpressions;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Features.Detection;

internal sealed class DetectionEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(ProjectRoutes.Detection, async ([FromRoute(Name = ProjectRoutes.Id)] string id, DetectionHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.GetAsync(id, ct)))
            .RequirePermission(ProjectPermissions.Detect, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsDetection").WithTags(ProjectsModule.Tag);

        routes.MapPost(ProjectRoutes.Detection, async ([FromRoute(Name = ProjectRoutes.Id)] string id, DetectionHandler handler, CancellationToken ct) =>
                TypedResults.Accepted((string?)null, await handler.RescanAsync(id, ct)))
            .RequirePermission(ProjectPermissions.Detect, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsDetection").WithTags(ProjectsModule.Tag);

        routes.MapPut(ProjectRoutes.DetectionServices, async ([FromRoute(Name = ProjectRoutes.Id)] string id, SaveServicesInput input,
                DetectionHandler handler, CancellationToken ct) => TypedResults.Ok(await handler.SaveServicesAsync(id, input, ct)))
            .RequirePermission(ProjectPermissions.Detect, ProjectRoutes.ResourceAsync)
            .WithName("putProjectsDetectionServices").WithTags(ProjectsModule.Tag);

        // "Let AI set it up": a read-only agent task on the project's code; the proposal is reviewed by the user before it is saved.
        routes.MapPost(ProjectRoutes.DetectionAiSetup, async ([FromRoute(Name = ProjectRoutes.Id)] string id, AiSetupInput? input,
                AiSetupHandler handler, CancellationToken ct) => TypedResults.Accepted((string?)null, await handler.StartAsync(id, input ?? new AiSetupInput(), ct)))
            .RequirePermission(ProjectPermissions.Detect, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsDetectionAiSetup").WithTags(ProjectsModule.Tag);

        routes.MapGet(ProjectRoutes.DetectionAiSetupRun, async ([FromRoute(Name = ProjectRoutes.Id)] string id, [FromRoute(Name = "task_id")] string taskId,
                AiSetupHandler handler, CancellationToken ct) => TypedResults.Ok(await handler.GetAsync(id, taskId, ct)))
            .RequirePermission(ProjectPermissions.Detect, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsDetectionAiSetup").WithTags(ProjectsModule.Tag);
    }
}

internal sealed class AiSetupInput
{
    public List<string>? ServiceNames { get; init; }
    public string? AgentId { get; init; }
}

/// <summary>OpenAPI <c>AiSetupRun</c>: where the agent's setup run stands and, when done, the proposed services (not saved yet).</summary>
internal sealed record AiSetupRunView(string TaskId, string Status, string Cost, string? Message, string? Code, string? Notes, IReadOnlyList<ServiceDto>? Services);

internal sealed class AiSetupHandler(ProjectScope scope, ProjectsDbContext db, ITaskLauncher launcher, IAgentDirectory agents)
{
    public const int MaxFocus = 20;

    public async Task<AiSetupRunView> StartAsync(string id, AiSetupInput input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var project = await scope.GetAsync(caller, id, ct);
        if (project.Status != ProjectStatuses.Ready)
        {
            throw Problems.Conflict("project_not_ready", "Wait until the project has been scanned.");
        }

        if (input.ServiceNames is { Count: > MaxFocus })
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["service_names"] = [$"Send at most {MaxFocus} names."] });
        }

        var agentId = string.IsNullOrWhiteSpace(input.AgentId) ? await agents.DefaultAgentIdAsync(caller, ct) : input.AgentId;
        if (agentId is null)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, "ai_setup_agent_missing", "No AI account is connected",
                "AI setup needs an AI account (for example Claude Code or Codex) in this workspace. Add one; its agent is created automatically.",
                actions: [new ProblemAction("Add account", "GET", "/settings/models")]);
        }

        var row = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == id, ct);
        var questions = row is null ? [] : JsonSerializer.Deserialize<List<DetectionQuestion>>(row.QuestionsJson, DetectionJson.Options) ?? [];
        var focus = (input.ServiceNames ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct().ToArray();
        var task = await launcher.LaunchAsync(caller, new TaskLaunch(agentId, AiSetup.Prompt(project.Name, focus, questions), id, Mode: "ask"), ct);
        return new AiSetupRunView(task.Id, "running", "0", null, null, null, null);
    }

    public async Task<AiSetupRunView> GetAsync(string id, string taskId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        await scope.GetAsync(caller, id, ct);
        var outcome = await launcher.OutcomeAsync(caller, taskId, ct);
        if (outcome is null || outcome.ProjectId != id)
        {
            throw Problems.NotFound("AI setup run not found");
        }

        return outcome.Status switch
        {
            "queued" or "running" => new AiSetupRunView(taskId, "running", outcome.Cost, null, null, null, null),
            "waiting_approval" or "waiting_input" or "waiting_plan_approval" => new AiSetupRunView(taskId, "waiting", outcome.Cost,
                outcome.Summary ?? "The agent is waiting for you in the task.", "ai_setup_waiting", null, null),
            "cancelled" => new AiSetupRunView(taskId, "cancelled", outcome.Cost, null, null, null, null),
            "succeeded" => Proposal(taskId, outcome),
            _ => new AiSetupRunView(taskId, "failed", outcome.Cost, outcome.Summary ?? "The AI setup did not finish.", "ai_setup_failed", null, null),
        };
    }

    private static AiSetupRunView Proposal(string taskId, TaskOutcome outcome)
    {
        var services = AiSetup.Parse(outcome.Summary);
        return services is null
            ? new AiSetupRunView(taskId, "failed", outcome.Cost, "The agent finished without a usable aihub.yaml. Run it again or set the services by hand.",
                "ai_setup_no_proposal", AiSetup.Notes(outcome.Summary), null)
            : new AiSetupRunView(taskId, "proposed", outcome.Cost, null, null, AiSetup.Notes(outcome.Summary), services.Select(DetectionView.WithDefaults).ToArray());
    }
}

internal sealed class SaveServicesInput
{
    public List<ServiceInput>? Services { get; init; }
}

/// <summary>OpenAPI <c>ProjectService</c> as sent by the UI.</summary>
internal sealed class ServiceInput
{
    public string? Name { get; init; }
    public string? Kind { get; init; }
    public string? Role { get; init; }
    public string? Path { get; init; }
    public string? StackId { get; init; }
    public int? Port { get; init; }
    public bool? Preview { get; init; }
    public bool? Enabled { get; init; }
    public string? Image { get; init; }
    public double? Confidence { get; init; }
    public string? Source { get; init; }
    public Dictionary<string, string>? Runtime { get; init; }
    public Dictionary<string, string>? Commands { get; init; }
}

internal sealed partial class DetectionHandler(ProjectsDbContext db, ProjectScope scope, StationClient station, TimeProvider clock)
{
    private const int MaxServices = 50;
    private static readonly string[] Roles = [ServiceRoles.Frontend, ServiceRoles.Backend, ServiceRoles.Worker, ServiceRoles.Database,
        ServiceRoles.Cache, ServiceRoles.Queue, ServiceRoles.Storage, ServiceRoles.Other];
    private static readonly string[] Sources = [ServiceSources.DevConfig, ServiceSources.Compose, ServiceSources.Detector, ServiceSources.Ai, ServiceSources.User];

    public async Task<DetectionView> GetAsync(string id, CancellationToken ct)
    {
        var project = await scope.GetAsync(id, ct);
        if (project.ProvisionErrorCode is not null)
        {
            throw RepositoryAccessProblems.Access(403);
        }

        if (project.Work == ProjectWork.Provision)
        {
            return DetectionView.From(project.Id, null);
        }

        var row = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == project.Id, ct);
        return DetectionView.From(project.Id, row);
    }

    public async Task<DetectionView> RescanAsync(string id, CancellationToken ct)
    {
        var project = await scope.GetAsync(id, ct);
        if (project.Work is not null)
        {
            throw Problems.Conflict("scan_in_progress", "The project is still being set up.");
        }

        // A clone that never finished has nothing to scan: do it again from the start.
        project.Work = project.DefaultBranch is null && project.SourceKind != SourceKinds.Empty ? ProjectWork.Provision : ProjectWork.Detect;
        project.Status = project.Work == ProjectWork.Provision ? ProjectStatuses.Cloning : ProjectStatuses.Detecting;
        project.ProfileStatus = ProfileStatuses.Detecting;
        project.Attempts = 0;
        project.LeaseUntil = null;
        await db.SaveChangesAsync(ct);
        var row = await db.Detections.SingleOrDefaultAsync(x => x.ProjectId == id, ct);
        if (row is not null)
        {
            row.Status = DetectionStatuses.Scanning;
            await db.SaveChangesAsync(ct);
        }

        return DetectionView.From(id, row);
    }

    public async Task<DetectionView> SaveServicesAsync(string id, SaveServicesInput input, CancellationToken ct)
    {
        var project = await scope.GetAsync(id, ct);
        var row = await db.Detections.SingleOrDefaultAsync(x => x.ProjectId == id, ct);
        if (project.Status != ProjectStatuses.Ready || row is null)
        {
            throw Problems.Conflict("project_not_ready", "Wait until the project has been scanned.");
        }

        var previous = ProjectView.ServicesOf(row).ToDictionary(x => x.Name);
        var services = Validate(input.Services, previous);
        try
        {
            string? existing = null;
            try
            {
                var (_, result) = await station.RunAsync(project.TenantId, project.RunnerId, "fs.read",
                    new { worktree_id = project.Id, path = AihubYaml.FileName, length = 128 * 1024 + 1 }, ct: ct);
                existing = result.TryGetProperty("content", out var text) ? text.GetString() : null;
            }
            catch (StationException error) when (error.Code == "not_found")
            {
                // The first service confirmation creates the project profile.
            }
            var yaml = AihubYaml.Write(project.Name, services, existing);
            await station.RunAsync(project.TenantId, project.RunnerId, "fs.write",
                new { worktree_id = project.Id, path = AihubYaml.FileName, content = yaml }, ct: ct);
        }
        catch (StationException exception)
        {
            throw new ProblemException(StatusCodes.Status502BadGateway, "runner_unavailable", "Could not write aihub.yaml on the server",
                exception.Message);
        }

        var now = clock.GetUtcNow();
        var log = JsonSerializer.Deserialize<List<DetectionLogLine>>(row.LogJson, DetectionJson.Options) ?? [];
        log.Add(new DetectionLogLine(now, AihubYaml.FileName, "info", $"Saved {services.Count} services to {AihubYaml.FileName}"));
        row.Status = DetectionStatuses.Done;
        row.Confidence = 1;
        row.ConfigSource = ServiceSources.DevConfig;
        row.ServicesJson = JsonSerializer.Serialize(services, DetectionJson.Options);
        row.LogJson = JsonSerializer.Serialize(log, DetectionJson.Options);
        row.QuestionsJson = "[]";
        row.ScannedAt = now;
        project.ProfileStatus = ProfileStatuses.Confirmed;
        await db.SaveChangesAsync(ct);
        return DetectionView.From(id, row);
    }

    internal static List<ServiceDto> Validate(List<ServiceInput>? input, Dictionary<string, ServiceDto> previous)
    {
        var errors = new Dictionary<string, string[]>();
        var result = new List<ServiceDto>();
        if (input is null || input.Count == 0 || input.Count > MaxServices)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["services"] = [$"Send between 1 and {MaxServices} services."] });
        }

        for (var i = 0; i < input.Count; i++)
        {
            var item = input[i];
            var key = $"services[{i}]";
            if (item.Name is null || !NamePattern().IsMatch(item.Name) || result.Any(x => x.Name == item.Name))
            {
                errors[key + ".name"] = ["Use a unique lowercase name (letters, digits, dashes)."];
            }

            var kind = item.Kind ?? ServiceKinds.App;
            if (kind is not (ServiceKinds.App or ServiceKinds.Service))
            {
                errors[key + ".kind"] = ["Kind must be app or service."];
            }

            if (item.Role is not null && !Roles.Contains(item.Role))
            {
                errors[key + ".role"] = ["Unknown role."];
            }

            if (item.Port is { } port && port is < 1 or > 65535)
            {
                errors[key + ".port"] = ["Port must be between 1 and 65535."];
            }

            if (item.Path is { } path && (path.StartsWith('/') || path.Split('/', '\\').Contains("..") || path.Contains('\0', StringComparison.Ordinal)))
            {
                errors[key + ".path"] = ["Path must stay inside the repository."];
            }

            if (item.Source is not null && !Sources.Contains(item.Source))
            {
                errors[key + ".source"] = ["Unknown source."];
            }

            if (item.Commands is { } configured && configured.Any(entry =>
                entry.Key is not ("install" or "build" or "run" or "migrate" or "test" or "ui_test" or "lint")
                || string.IsNullOrWhiteSpace(entry.Value) || entry.Value.Length > 4096 || entry.Value.Contains('\0', StringComparison.Ordinal)))
            {
                errors[key + ".commands"] = ["Use supported command names and non-empty commands of at most 4096 characters."];
            }

            if (errors.Count > 0 || item.Name is null)
            {
                continue;
            }

            var before = previous.GetValueOrDefault(item.Name);
            var commands = item.Commands ?? before?.Commands;
            result.Add(new ServiceDto
            {
                Name = item.Name,
                Kind = kind,
                Role = item.Role ?? before?.Role ?? ServiceRoles.Other,
                Path = item.Path ?? before?.Path,
                StackId = item.StackId ?? before?.StackId,
                Port = item.Port ?? before?.Port,
                Preview = item.Preview ?? before?.Preview ?? true,
                Enabled = item.Enabled ?? true,
                Image = item.Image ?? before?.Image,
                Confidence = 1,
                NeedsInput = false,
                Source = before?.Source ?? ServiceSources.User,
                Runtime = item.Runtime ?? before?.Runtime,
                Commands = commands,
                CommandSources = commands?.ToDictionary(entry => entry.Key, entry =>
                    before?.Commands?.GetValueOrDefault(entry.Key) == entry.Value
                        ? before.CommandSources?.GetValueOrDefault(entry.Key) ?? before.Source
                        : ServiceSources.User),
            });
        }

        return errors.Count > 0 ? throw Problems.Validation(errors) : result;
    }

    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{0,30}$")]
    private static partial Regex NamePattern();
}
