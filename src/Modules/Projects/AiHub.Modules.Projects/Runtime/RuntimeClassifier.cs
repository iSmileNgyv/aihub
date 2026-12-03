using System.Text.Json;
using AiHub.Modules.Projects.Persistence;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>A container as <c>docker.ps</c> reports it.</summary>
internal sealed record ContainerInfo(string Service, string State, string? Health, int? ExitCode)
{
    public static IReadOnlyList<ContainerInfo> ParseAll(JsonElement output)
    {
        if (output.ValueKind != JsonValueKind.Object || !output.TryGetProperty("containers", out var list) || list.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return list.EnumerateArray().Select(x => new ContainerInfo(
            Text(x, "service") ?? string.Empty,
            Text(x, "state") ?? string.Empty,
            Text(x, "health"),
            x.TryGetProperty("exit_code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var value) ? value : null)).ToList();
    }

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>Turns container facts into per-service and project states. Pure, so it is easy to test.</summary>
internal static class RuntimeClassifier
{
    public static ServiceStatus Classify(PlannedService service, ContainerInfo? container, bool startingPhase)
    {
        var kind = service.IsApp ? "app" : "service";
        if (container is null)
        {
            return new ServiceStatus(service.Source, kind, startingPhase ? ServiceStates.Starting : ServiceStates.Stopped, null, null);
        }

        var state = container.State switch
        {
            "running" when container.Health == "unhealthy" => ServiceStates.Crashed,
            "running" when container.Health == "starting" => ServiceStates.Starting,
            "running" => ServiceStates.Running,
            "created" or "restarting" => ServiceStates.Starting,
            "exited" or "dead" => container.ExitCode is 0 ? ServiceStates.Stopped : ServiceStates.Crashed,
            _ => ServiceStates.Stopped,
        };
        return new ServiceStatus(service.Source, kind, state, container.ExitCode, null);
    }

    public static string RepositoryState(string current, IReadOnlyList<ServiceStatus> statuses)
    {
        if (statuses.Any(x => x.State == ServiceStates.Crashed))
            return RuntimeStates.Crashed;
        if (statuses.Any(x => x.State == ServiceStates.Running) &&
            statuses.All(x => x.State == ServiceStates.Running || x.State == ServiceStates.Stopped && x.ExitCode == 0))
            return RuntimeStates.Running;
        return current == RuntimeStates.Running && statuses.All(x => x.State == ServiceStates.Stopped)
            ? RuntimeStates.Stopped : RuntimeStates.Starting;
    }

    public static string ProjectState(string current, IReadOnlyList<ServiceStatus> statuses, PlannedService? preview)
    {
        if (statuses.Any(x => x.State == ServiceStates.Crashed))
        {
            return RuntimeStates.Crashed;
        }

        if (statuses.Count > 0 && statuses.All(x => x.State == ServiceStates.Running))
        {
            return RuntimeStates.Running;
        }

        var previewStatus = preview is null ? null : statuses.FirstOrDefault(x => x.Name == preview.Source);
        if (current == RuntimeStates.Running)
        {
            if (previewStatus?.State == ServiceStates.Running)
            {
                return RuntimeStates.Running;
            }

            if (statuses.All(x => x.State == ServiceStates.Stopped))
            {
                return RuntimeStates.Stopped;
            }
        }

        return RuntimeStates.Starting;
    }
}
