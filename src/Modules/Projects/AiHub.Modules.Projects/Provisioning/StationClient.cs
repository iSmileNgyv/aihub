using System.Text.Json;
using AiHub.Modules.Runners.Contracts;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Provisioning;

internal sealed class StationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>Runs station tools through the Runners module and reads their results.</summary>
internal sealed class StationClient(IRunnerJobDispatcher dispatcher, IOptions<ProjectOptions> options)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<(RunnerJob Job, JsonElement Output)> RunAsync(string tenantId, string runnerId, string tool, object input,
        TimeSpan? timeout = null, IReadOnlyDictionary<string, string>? secrets = null, Func<string, Task>? onDispatched = null, string? managedProjectId = null, bool pinned = false, CancellationToken ct = default)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(options.Value.ToolTimeoutSeconds);
        var job = await dispatcher.DispatchAsync(
            new RunnerJobRequest(tenantId, runnerId, tool, JsonSerializer.SerializeToElement(input, Json), Timeout: limit, Secrets: secrets,
                Pinned: pinned || managedProjectId is not null, ManagedProjectId: managedProjectId), ct);
        if (onDispatched is not null)
        {
            await onDispatched(job.Id);
        }

        job = await dispatcher.WaitAsync(tenantId, job.Id, limit + TimeSpan.FromSeconds(30), ct);
        if (job.Status != RunnerJobStatus.Succeeded)
        {
            throw new StationException(job.Error?.Code ?? job.Status.ToString().ToLowerInvariant(),
                job.Error?.Message ?? $"The station job ended as {job.Status}.");
        }

        return (job, job.Output ?? default);
    }

    public Task<IReadOnlyList<RunnerJobEvent>> EventsAsync(string tenantId, string jobId, CancellationToken ct) =>
        dispatcher.GetEventsAsync(tenantId, jobId, 0, ct);
}
