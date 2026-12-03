using System.Text.Json;
using System.Text.RegularExpressions;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Projects.Runtime;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Projects.Containers;

internal static class ContainerActions
{
    public const string Start = "start";
    public const string Stop = "stop";
    public const string Restart = "restart";
    public const string Exec = "exec";
    public const string PortOpen = "port_open";
}

/// <summary>One container of a project's compose, with what the station knows about its use of the server.</summary>
internal sealed record ContainerView(
    string Id, string Name, string Image, string State, string Status, string? Health, string? Service, IReadOnlyList<string> Ports,
    string? RunningFor, int? ExitCode, double? CpuPercent, long? MemBytes, long? MemLimitBytes, IReadOnlyList<PortLink> Links);

internal sealed record ContainerList(string ProjectId, string ComposeProject, IReadOnlyList<ContainerView> Containers, long TotalMemBytes);

internal sealed record ExecOutput(string Text, bool Truncated);

internal sealed record ExecView(int ExitCode, ExecOutput Stdout, ExecOutput Stderr);

/// <summary>The project's containers on its server (a VPS station or the project's own station), listed, started, stopped and used.</summary>
internal sealed partial class ProjectContainers(
    ProjectScope scope, RuntimePlacement placement, StationClient station, ProjectsDbContext db, IPrefixedIdGenerator ids, ICurrentUser user, TimeProvider clock,
    Microsoft.Extensions.Options.IOptions<PreviewOptions> preview)
{
    private const int MaxCommandLength = 4096;

    public async Task<ContainerList> ListAsync(string projectId, CancellationToken ct)
    {
        var (row, target, compose) = await ResolveAsync(projectId, ct);
        var (_, ps) = await station.RunAsync(row.TenantId, target.Id, "docker.ps",
            new { all = true, compose_project = compose, worktree_id = row.Id }, ct: ct, managedProjectId: target.ProjectId);
        var stats = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        try
        {
            var (_, usage) = await station.RunAsync(row.TenantId, target.Id, "docker.stats",
                new { compose_project = compose, worktree_id = row.Id }, ct: ct, managedProjectId: target.ProjectId);
            if (usage.ValueKind == JsonValueKind.Object && usage.TryGetProperty("containers", out var rows) && rows.ValueKind == JsonValueKind.Array)
                foreach (var item in rows.EnumerateArray())
                    if (Text(item, "id") is { } id) stats[id] = item;
        }
        catch (StationException)
        {
            // Usage is a nicety: the list is still useful without it.
        }

        var containers = new List<ContainerView>();
        var linked = preview.Value.TunnelFor(row.VpsId) is { PortsProxy.Length: > 0 };
        var published = new List<PublishedPort>();
        if (ps.ValueKind == JsonValueKind.Object && ps.TryGetProperty("containers", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in list.EnumerateArray())
            {
                var id = Text(item, "id") ?? "";
                stats.TryGetValue(id, out var usage);
                var texts = item.TryGetProperty("ports", out var ports) && ports.ValueKind == JsonValueKind.Array
                    ? ports.EnumerateArray().Select(x => x.GetString() ?? "").Where(x => x.Length > 0).ToArray() : [];
                var running = Text(item, "state") is "running" or "restarting";
                var parsed = running ? PublishedPorts.Parse(texts) : [];
                published.AddRange(parsed);
                containers.Add(new ContainerView(
                    id, Text(item, "name") ?? "", Text(item, "image") ?? "", Text(item, "state") ?? "", Text(item, "status") ?? "", Text(item, "health"),
                    Text(item, "service"), texts,
                    Text(item, "running_for"), Number(item, "exit_code") is { } code ? (int)code : null,
                    usage.ValueKind == JsonValueKind.Object ? Number(usage, "cpu_percent") : null,
                    usage.ValueKind == JsonValueKind.Object ? (long?)Number(usage, "mem_bytes") : null,
                    usage.ValueKind == JsonValueKind.Object ? (long?)Number(usage, "mem_limit_bytes") : null,
                    linked ? parsed.Select(x => new PortLink(x.Port, x.ContainerPort, PreviewHosts.Url(row.Id, preview.Value.Domain, x.Port))).ToArray() : []));
            }
        }
        if (linked) PreviewPorts.Remember(row.Id, published);

        return new ContainerList(row.Id, compose, containers.OrderBy(x => x.Service ?? x.Name, StringComparer.Ordinal).ToList(), containers.Sum(x => x.MemBytes ?? 0));
    }

    public async Task<ContainerView?> ActionAsync(string projectId, string containerId, string action, CancellationToken ct)
    {
        if (action is not (ContainerActions.Start or ContainerActions.Stop or ContainerActions.Restart))
            throw Problems.Validation(new Dictionary<string, string[]> { ["action"] = ["Use start, stop or restart."] });
        RequireContainerId(containerId);
        var (row, target, compose) = await ResolveAsync(projectId, ct);
        JsonElement output;
        try
        {
            (_, output) = await station.RunAsync(row.TenantId, target.Id, "docker.container.action",
                new { compose_project = compose, worktree_id = row.Id, container_id = containerId, action }, TimeSpan.FromSeconds(120), ct: ct, managedProjectId: target.ProjectId);
        }
        catch (StationException error)
        {
            throw Failure(error);
        }

        var view = output.ValueKind == JsonValueKind.Object && output.TryGetProperty("container", out var item) && item.ValueKind == JsonValueKind.Object
            ? new ContainerView(Text(item, "id") ?? containerId, Text(item, "name") ?? "", Text(item, "image") ?? "", Text(item, "state") ?? "",
                Text(item, "status") ?? "", Text(item, "health"), Text(item, "service"), [], Text(item, "running_for"), null, null, null, null, []) : null;
        await AuditAsync(row, action, containerId, view?.Name, null, ct);
        return view;
    }

    /// <summary>One non-interactive command inside the container; every run is audited with the command text.</summary>
    public async Task<ExecView> ExecAsync(string projectId, string containerId, string? command, CancellationToken ct)
    {
        RequireContainerId(containerId);
        if (string.IsNullOrWhiteSpace(command) || command.Length > MaxCommandLength || command.Contains('\0', StringComparison.Ordinal))
            throw Problems.Validation(new Dictionary<string, string[]> { ["command"] = ["Enter a command of up to 4096 characters."] });
        var (row, target, compose) = await ResolveAsync(projectId, ct);
        await AuditAsync(row, ContainerActions.Exec, containerId, null, command, ct);
        JsonElement output;
        try
        {
            (_, output) = await station.RunAsync(row.TenantId, target.Id, "docker.container.exec",
                new { compose_project = compose, worktree_id = row.Id, container_id = containerId, command, timeout_s = 60 }, TimeSpan.FromSeconds(75), ct: ct, managedProjectId: target.ProjectId);
        }
        catch (StationException error)
        {
            throw Failure(error);
        }

        return new ExecView(
            (int)(Number(output, "exit_code") ?? -1),
            Streamed(output, "stdout"), Streamed(output, "stderr"));
    }

    internal async Task<(ProjectRow Row, RuntimeStation Target, string Compose)> ResolveAsync(string projectId, CancellationToken ct)
    {
        var row = await scope.GetAsync(projectId, ct);
        if (row.Status != ProjectStatuses.Ready)
            throw Problems.Conflict("project_not_ready", "The project is not ready yet", "Wait until the code is on the server.");
        try
        {
            return (row, await placement.ResolveAsync(row, ct), ProjectRuntimeNames.ComposeProject(row.Id));
        }
        catch (ProblemException) when (row.VpsId is not null)
        {
            throw Problems.Conflict("vps_unavailable", "The project's server is unavailable");
        }
    }

    internal async Task AuditAsync(ProjectRow row, string action, string? containerId, string? containerName, string? detail, CancellationToken ct)
    {
        db.ContainerAudit.Add(new ContainerAuditRow
        {
            Id = ids.Create(ContainerAuditRow.IdPrefix), TenantId = row.TenantId, ProjectId = row.Id, ActorId = user.UserId, Action = action,
            ContainerId = containerId, ContainerName = containerName, Detail = detail?.Length > 500 ? detail[..500] : detail, At = clock.GetUtcNow(),
        });
        await db.SaveChangesAsync(ct);
    }

    private static ProblemException Failure(StationException error) => error.Code switch
    {
        "not_found" => Problems.NotFound("Container not found"),
        "invalid_input" => Problems.Conflict("container_not_in_project", "That container does not belong to this project", error.Message),
        _ => Problems.Conflict("container_failed", "The server could not do that", error.Message),
    };

    private static void RequireContainerId(string id)
    {
        if (!ContainerId().IsMatch(id))
            throw Problems.Validation(new Dictionary<string, string[]> { ["container_id"] = ["Use a container id from the list."] });
    }

    [GeneratedRegex("^[0-9a-f]{12,64}$")]
    private static partial Regex ContainerId();

    private static ExecOutput Streamed(JsonElement output, string name) =>
        output.ValueKind == JsonValueKind.Object && output.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? new ExecOutput(Text(value, "text") ?? "", value.TryGetProperty("truncated", out var cut) && cut.ValueKind == JsonValueKind.True) : new ExecOutput("", false);

    internal static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static double? Number(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;
}

/// <summary>Who did what to a project's containers (start, stop, restart, exec with the command, database admin).</summary>
internal sealed class ContainerAuditRow
{
    internal const string IdPrefix = "cau";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string ProjectId { get; init; }
    public required string ActorId { get; init; }
    public required string Action { get; init; }
    public string? ContainerId { get; init; }
    public string? ContainerName { get; init; }
    public string? Detail { get; init; }
    public required DateTimeOffset At { get; init; }
}
