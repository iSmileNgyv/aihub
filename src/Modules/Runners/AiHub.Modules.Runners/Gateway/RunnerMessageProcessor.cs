using System.Text.Json;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Runners.Features;
using AiHub.Modules.Runners.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Gateway;

/// <summary>Applies one authenticated runner frame (PROTOCOL.md "Həyat dövrü" and "Etibarlı çatdırılma").</summary>
internal sealed class RunnerMessageProcessor(
    RunnersDbContext db, RunnerNotifier notifier, JobSecrets secrets,
    IEnumerable<IRunnerJobObserver> observers, IOptions<RunnerOptions> options, TimeProvider clock, ILogger<RunnerMessageProcessor> logger)
{
    private const string TypeEvent = "job.event";
    private const string TypeCheckpoint = "job.checkpoint";
    private const string TypeResult = "job.result";

    public async Task ProcessAsync(RunnerConnection connection, JsonElement message, CancellationToken ct)
    {
        connection.Touch(clock.GetUtcNow());
        var type = message.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        switch (type)
        {
            case "ping":
                await PingAsync(connection, message, ct);
                break;
            case "pong":
                break;
            case "job.accept":
                await AcceptAsync(connection, message, ct);
                break;
            case "job.reject":
                await RejectAsync(connection, message, ct);
                break;
            case TypeEvent or TypeCheckpoint or TypeResult:
                await JobMessageAsync(connection, message, type, ct);
                break;
            case "stream.open" or "stream.data" or "stream.resize" or "stream.close" or "update.failed":
                break;
            default:
                await connection.SendAsync(new { Type = "error", Code = "unsupported", Message = $"Unsupported message type '{type}'." }, ct);
                break;
        }
    }

    private async Task PingAsync(RunnerConnection connection, JsonElement message, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var lease = now.AddSeconds(options.Value.LeaseSeconds);
        if (message.TryGetProperty("jobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array)
        {
            foreach (var job in jobs.EnumerateArray())
            {
                var (jobId, attempt) = Ref(job);
                if (jobId is not null)
                {
                    await db.Jobs.Where(x => x.Id == jobId && x.Attempt == attempt && x.RunnerId == connection.RunnerId
                                             && (x.Status == JobStates.Assigned || x.Status == JobStates.Running))
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.LeaseExpiresAt, lease), ct);
                }
            }
        }

        int? running = null, cpuCount = null;
        double? cpu = null, mem = null;
        long? disk = null;
        long? memTotal = null, memUsed = null, diskTotal = null, diskUsed = null;
        if (message.TryGetProperty("load", out var load) && load.ValueKind == JsonValueKind.Object)
        {
            running = load.TryGetProperty("running", out var r) && r.TryGetInt32(out var rv) ? rv : null;
            cpu = load.TryGetProperty("cpu", out var c) && c.TryGetDouble(out var cv) ? cv : null;
            mem = load.TryGetProperty("mem", out var m) && m.TryGetDouble(out var mv) ? mv : null;
            disk = load.TryGetProperty("disk_free", out var d) && d.TryGetInt64(out var dv) ? dv : null;
            cpuCount = ReadCpuCount(load);
            memTotal = Bytes(load, "mem_total");
            memUsed = Bytes(load, "mem_used", allowZero: true);
            diskTotal = Bytes(load, "disk_total");
            diskUsed = Bytes(load, "disk_used", allowZero: true);
        }

        await db.Runners.Where(x => x.Id == connection.RunnerId).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.LastSeenAt, now)
            .SetProperty(x => x.LoadRunning, running)
            .SetProperty(x => x.LoadCpu, cpu)
            .SetProperty(x => x.LoadMem, mem)
            .SetProperty(x => x.LoadDiskFree, disk)
            .SetProperty(x => x.CpuCount, cpuCount)
            .SetProperty(x => x.MemTotalBytes, memTotal)
            .SetProperty(x => x.MemUsedBytes, memUsed)
            .SetProperty(x => x.DiskTotalBytes, diskTotal)
            .SetProperty(x => x.DiskUsedBytes, diskUsed), ct);

        // Answer after the heartbeat is persisted so a pong means "recorded".
        await connection.SendAsync(new { Type = "pong" }, ct);

        if (running is { } jobsRunning && cpu is { } cpuLoad && mem is { } memLoad && disk is { } diskFree
            && connection.MetricDue(now, RunnerProtocol.MetricsInterval))
        {
            db.MetricPoints.Add(new MetricPointRow
            {
                RunnerId = connection.RunnerId, At = now, Cpu = cpuLoad, Mem = memLoad, DiskFree = diskFree, Running = jobsRunning,
            });
            await db.SaveChangesAsync(ct);
            await notifier.MetricsAsync(connection.RunnerId,
                new MetricPointView(now, cpuLoad * 100, memLoad * 100, memUsed, diskFree, jobsRunning, memTotal, diskUsed, diskTotal, cpuCount), ct);
        }
    }

    internal static int? ReadCpuCount(JsonElement load) =>
        load.TryGetProperty("cpu_count", out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var cpuCount) && cpuCount > 0 ? cpuCount : null;

    /// <summary>A byte count the station reports in <c>ping.load</c>; missing means unknown (older stations). Totals must be positive.</summary>
    private static long? Bytes(JsonElement load, string name, bool allowZero = false) =>
        load.TryGetProperty(name, out var value) && value.TryGetInt64(out var bytes) && bytes >= (allowZero ? 0 : 1) ? bytes : null;

    private async Task AcceptAsync(RunnerConnection connection, JsonElement message, CancellationToken ct)
    {
        var (jobId, attempt) = Ref(message);
        var job = await FindAsync(jobId, ct);
        if (job is null || job.RunnerId != connection.RunnerId || job.Attempt != attempt)
        {
            await RevokeAsync(connection, jobId, attempt, ct);
            return;
        }

        if (job.Status == JobStates.Assigned)
        {
            job.Status = JobStates.Running;
            job.AcceptedAt = clock.GetUtcNow();
        }

        if (JobStates.IsActive(job.Status))
        {
            job.LeaseExpiresAt = clock.GetUtcNow().AddSeconds(options.Value.LeaseSeconds);
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task RejectAsync(RunnerConnection connection, JsonElement message, CancellationToken ct)
    {
        var (jobId, attempt) = Ref(message);
        var job = await FindAsync(jobId, ct);
        if (job is null || job.RunnerId != connection.RunnerId || job.Attempt != attempt || JobStates.IsFinished(job.Status))
        {
            return;
        }

        message = secrets.Redact(job.Id, message);
        var reason = message.TryGetProperty("reason", out var r) ? r.GetString() ?? "rejected" : "rejected";
        var text = message.TryGetProperty("message", out var m) ? m.GetString() : null;
        if (reason == "overloaded" && job.Attempt < options.Value.MaxAttempts)
        {
            Requeue(job);
        }
        else
        {
            Finish(job, JobStates.Failed, null, new RunnerJobError(reason, text ?? $"Runner rejected the job: {reason}.", false));
        }

        await db.SaveChangesAsync(ct);
    }

    private async Task JobMessageAsync(RunnerConnection connection, JsonElement message, string type, CancellationToken ct)
    {
        var (jobId, attempt) = Ref(message);
        var job = await FindAsync(jobId, ct);
        if (job is null || job.RunnerId != connection.RunnerId || job.Attempt != attempt
            || !message.TryGetProperty("seq", out var seqElement) || !seqElement.TryGetInt64(out var seq) || seq < 1)
        {
            await RevokeAsync(connection, jobId, attempt, ct);
            return;
        }

        if (JobStates.IsFinished(job.Status))
        {
            // Acknowledge replays without persisting frames after the job's secrets have been released.
            await connection.SendAsync(new { Type = "ack", JobId = job.Id, Attempt = attempt, Seq = seq }, ct);
            return;
        }

        message = secrets.Redact(job.Id, message);
        var now = clock.GetUtcNow();
        var inserted = await db.Database.ExecuteSqlInterpolatedAsync(
            $"""
             INSERT INTO runners.job_events (job_id, attempt, seq, type, payload_json, received_at)
             VALUES ({job.Id}, {attempt}, {seq}, {type}, {message.GetRawText()}::jsonb, {now})
             ON CONFLICT DO NOTHING
             """, ct);

        // Duplicates (reconnect re-sends) are harmless: acknowledge again and do nothing else.
        await connection.SendAsync(new { Type = "ack", JobId = job.Id, Attempt = attempt, Seq = seq }, ct);
        if (inserted == 0)
        {
            return;
        }

        if (JobStates.IsActive(job.Status) && type != TypeResult)
        {
            job.LeaseExpiresAt = now.AddSeconds(options.Value.LeaseSeconds);
            job.Status = JobStates.Running;
            job.AcceptedAt ??= now;
        }

        if (type == TypeResult)
        {
            ApplyResult(job, message);
        }

        await db.SaveChangesAsync(ct);

        var row = new JobEventRow { JobId = job.Id, Attempt = attempt, Seq = seq, Type = type, PayloadJson = message.GetRawText(), ReceivedAt = now };
        foreach (var observer in observers)
        {
            try
            {
                await observer.OnEventAsync(JobMapping.ToContract(job), JobMapping.ToContract(row), ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                RunnerLog.ObserverFailed(logger, exception, job.Id);
            }
        }
    }

    private void ApplyResult(JobRow job, JsonElement message)
    {
        var status = message.TryGetProperty("status", out var s) ? s.GetString() : null;
        string? output = message.TryGetProperty("output", out var o) && o.ValueKind == JsonValueKind.Object ? o.GetRawText() : null;
        RunnerJobError? error = null;
        if (message.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object)
        {
            error = new RunnerJobError(
                e.TryGetProperty("code", out var code) ? code.GetString() ?? "error" : "error",
                e.TryGetProperty("message", out var text) ? text.GetString() ?? string.Empty : string.Empty,
                e.TryGetProperty("retryable", out var retry) && retry.ValueKind == JsonValueKind.True);
        }

        if (status == "failed" && error is { Retryable: true } && job.Attempt < options.Value.MaxAttempts)
        {
            Requeue(job);
            return;
        }

        Finish(job, status switch
        {
            "succeeded" => JobStates.Succeeded,
            "cancelled" => JobStates.Cancelled,
            _ => JobStates.Failed,
        }, output, error);
    }

    private void Requeue(JobRow job)
    {
        job.Attempt++;
        job.Status = JobStates.Queued;
        job.LeaseExpiresAt = null;
        job.AcceptedAt = null;
        job.NotBefore = clock.GetUtcNow().AddSeconds(Math.Pow(2, job.Attempt - 1));
    }

    private void Finish(JobRow job, string status, string? output, RunnerJobError? error)
    {
        job.Status = status;
        job.OutputJson = output;
        job.ErrorJson = error is null ? null : JsonSerializer.Serialize(error, WireJson.Options);
        job.FinishedAt = clock.GetUtcNow();
        job.LeaseExpiresAt = null;
        secrets.Remove(job.Id);
    }

    private Task<JobRow?> FindAsync(string? jobId, CancellationToken ct) =>
        jobId is null ? Task.FromResult<JobRow?>(null) : db.Jobs.SingleOrDefaultAsync(x => x.Id == jobId, ct);

    private static ValueTask RevokeAsync(RunnerConnection connection, string? jobId, int attempt, CancellationToken ct) =>
        jobId is null
            ? ValueTask.CompletedTask
            : connection.SendAsync(new { Type = "job.revoked", JobId = jobId, Attempt = attempt }, ct);

    private static (string? JobId, int Attempt) Ref(JsonElement message) =>
        (message.TryGetProperty("job_id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null,
            message.TryGetProperty("attempt", out var a) && a.TryGetInt32(out var attempt) ? attempt : 0);

    /// <summary>Cumulative acknowledgement: the highest seq such that every seq up to it is stored.</summary>
    public static async Task<long> ContiguousSeqAsync(RunnersDbContext db, string jobId, int attempt, CancellationToken ct)
    {
        var seqs = await db.JobEvents.Where(x => x.JobId == jobId && x.Attempt == attempt)
            .OrderBy(x => x.Seq).Select(x => x.Seq).ToListAsync(ct);
        long expected = 1;
        foreach (var seq in seqs)
        {
            if (seq != expected)
            {
                break;
            }

            expected++;
        }

        return expected - 1;
    }

}
