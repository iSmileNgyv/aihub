using System.Text.Json;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Persistence;

namespace AiHub.Modules.Runners.Gateway;

internal static class JobMapping
{
    public static RunnerJob ToContract(JobRow row) => new(
        row.Id, row.TenantId, row.RunnerId, row.TaskId, row.Tool, row.Attempt, Status(row.Status),
        JsonDocument.Parse(row.InputJson).RootElement.Clone(),
        row.OutputJson is null ? null : JsonDocument.Parse(row.OutputJson).RootElement.Clone(),
        row.ErrorJson is null ? null : JsonSerializer.Deserialize<RunnerJobError>(row.ErrorJson, WireJson.Options),
        row.CreatedAt, row.FinishedAt);

    public static RunnerJobEvent ToContract(JobEventRow row) => new(
        row.Attempt, row.Seq, row.Type, JsonDocument.Parse(row.PayloadJson).RootElement.Clone(), row.ReceivedAt);

    public static RunnerJobStatus Status(string status) => status switch
    {
        JobStates.Queued => RunnerJobStatus.Queued,
        JobStates.Assigned => RunnerJobStatus.Assigned,
        JobStates.Running => RunnerJobStatus.Running,
        JobStates.Succeeded => RunnerJobStatus.Succeeded,
        JobStates.Cancelled => RunnerJobStatus.Cancelled,
        _ => RunnerJobStatus.Failed,
    };
}
