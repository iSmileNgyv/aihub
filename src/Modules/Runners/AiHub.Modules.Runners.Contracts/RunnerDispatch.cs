using System.Text.Json;

namespace AiHub.Modules.Runners.Contracts;

/// <summary>Lifecycle of a job on a runner. <c>Queued</c> jobs wait for an online runner that offers the tool.</summary>
public enum RunnerJobStatus
{
    Queued,
    Assigned,
    Running,
    Succeeded,
    Failed,
    Cancelled,
}

/// <summary>A tool call to run on a runner (see <c>contracts/runner/TOOLS-station.md</c>).</summary>
public sealed record RunnerJobRequest(
    string TenantId,
    string RunnerId,
    string Tool,
    JsonElement Input,
    string? TaskId = null,
    TimeSpan? Timeout = null,
    bool Interactive = false,
    IReadOnlyDictionary<string, string>? Secrets = null,
    JsonElement? Checkpoint = null,
    string? JobId = null,
    bool Pinned = false,
    string? ManagedProjectId = null);

public sealed record RunnerJobError(string Code, string Message, bool Retryable);

/// <summary>One persisted runner message of a job (<c>job.event</c>, <c>job.checkpoint</c> or <c>job.result</c>).</summary>
public sealed record RunnerJobEvent(int Attempt, long Seq, string Type, JsonElement Payload, DateTimeOffset ReceivedAt);

public sealed record RunnerJob(
    string Id,
    string TenantId,
    string RunnerId,
    string TaskId,
    string Tool,
    int Attempt,
    RunnerJobStatus Status,
    JsonElement Input,
    JsonElement? Output,
    RunnerJobError? Error,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinishedAt)
{
    public bool IsFinished => Status is RunnerJobStatus.Succeeded or RunnerJobStatus.Failed or RunnerJobStatus.Cancelled;
}

/// <summary>
/// Assigns signed jobs to runners and exposes their progress. The hub signs every <c>job.assign</c>; events arrive
/// with <c>seq</c>, are acknowledged and de-duplicated by <c>(job_id, attempt, seq)</c> by the gateway.
/// </summary>
public interface IRunnerJobDispatcher
{
    /// <summary>Creates the job and sends it right away when the runner is online (otherwise on its next connection).</summary>
    Task<RunnerJob> DispatchAsync(RunnerJobRequest request, CancellationToken cancellationToken);

    Task<RunnerJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken);

    /// <summary>Events of the job in <c>seq</c> order; <paramref name="afterSeq"/> pages through them.</summary>
    Task<IReadOnlyList<RunnerJobEvent>> GetEventsAsync(string tenantId, string jobId, long afterSeq, CancellationToken cancellationToken);

    /// <summary>Waits until the job is finished (or <paramref name="timeout"/> passes) and returns its latest state.</summary>
    Task<RunnerJob> WaitAsync(string tenantId, string jobId, TimeSpan timeout, CancellationToken cancellationToken);

    /// <summary>Sends <c>job.input</c> (a follow-up message or a permission decision) to an interactive job that is running.</summary>
    Task SendInputAsync(string tenantId, string jobId, JsonElement data, CancellationToken cancellationToken);

    /// <summary>Sends <c>job.cancel</c>; the runner answers with a <c>cancelled</c> result.</summary>
    Task CancelAsync(string tenantId, string jobId, string? reason, CancellationToken cancellationToken);
}

/// <summary>Finds jobs already dispatched even if the task has yet to persist its latest saga state.</summary>
public interface ITaskRunnerJobs
{
    Task<IReadOnlyList<string>> UnfinishedIdsAsync(string tenantId, string taskId, string tool, CancellationToken cancellationToken);
}

/// <summary>Optional hook: register an implementation to be told about job progress (for example a Tasks timeline).</summary>
public interface IRunnerJobObserver
{
    Task OnEventAsync(RunnerJob job, RunnerJobEvent jobEvent, CancellationToken cancellationToken);
}

/// <summary>A runner (server) as seen by other modules.</summary>
public sealed record RunnerSummary(
    string Id,
    string TenantId,
    string Name,
    string Kind,
    bool Online,
    IReadOnlyList<string> Capabilities,
    long? MemTotalBytes = null,
    long? MemUsedBytes = null,
    bool PlatformManaged = false);

/// <summary>Ownership key reserved for operator-managed stations. It is not a tenant ID.</summary>
public static class PlatformStationScope
{
    public const string OwnerId = "platform";
    public const string ConfigurationKey = "Vps:PlatformRunnerIds";
}

public interface IRunnerDirectory
{
    Task<IReadOnlyList<RunnerSummary>> ListAsync(string tenantId, CancellationToken cancellationToken);
}
