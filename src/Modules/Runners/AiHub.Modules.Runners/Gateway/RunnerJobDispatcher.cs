using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Persistence;
using AiHub.Modules.Runners.Features.Vps;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Gateway;

internal sealed class RunnerJobDispatcher(
    RunnersDbContext db, JobAssigner assigner, JobSecrets secrets, RunnerConnections connections,
    IPrefixedIdGenerator ids, IOptions<RunnerOptions> options, TimeProvider clock, IProjectDirectory projects, RunnerAccess access) : IRunnerJobDispatcher, ITaskRunnerJobs
{
    private const string RunnerCliTool = "agent.cli";

    public async Task<RunnerJob> DispatchAsync(RunnerJobRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrWhiteSpace(request.Tool))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["tool"] = ["Tool is required."] });
        }

        var runner = await access.GetAsync(request.TenantId, request.RunnerId, cancellationToken);
        if (runner.RevokedAt is not null)
        {
            throw Problems.Conflict("runner_revoked", "Runner is revoked");
        }

        var hostTool = VpsTools.HostOperations.Contains(request.Tool);
        if (request.Tool == RunnerCliTool && runner.Kind != RunnerProtocol.StationKind ||
            hostTool != (runner.Kind == RunnerProtocol.HostKind) || hostTool && !request.Pinned ||
            request.ManagedProjectId is not null && runner.Kind != RunnerProtocol.HandKind ||
            runner.Kind == RunnerProtocol.HandKind && (!request.Pinned || (request.ManagedProjectId is null
                ? !VpsTools.HandOperations.Contains(request.Tool)
                : !await IsManagedProjectOperationAsync(request, cancellationToken))))
        {
            throw Problems.Conflict("runner_tool_unavailable", "The runner cannot execute this tool.");
        }

        var now = clock.GetUtcNow();
        var timeout = request.Timeout ?? TimeSpan.FromSeconds(options.Value.DefaultJobTimeoutSeconds);
        var job = new JobRow
        {
            Id = request.JobId ?? ids.Create(JobRow.IdPrefix),
            TenantId = request.TenantId,
            RunnerId = request.RunnerId,
            TaskId = request.TaskId ?? ids.Create("task"),
            Tool = request.Tool,
            Status = JobStates.Queued,
            InputJson = request.Input.GetRawText(),
            CheckpointJson = request.Checkpoint?.GetRawText(),
            Interactive = request.Interactive,
            Pinned = request.Pinned,
            TimeoutSeconds = request.Timeout is null ? null : (int)Math.Ceiling(request.Timeout.Value.TotalSeconds),
            Deadline = TruncateToSeconds(now + timeout),
            CreatedAt = now,
        };
        secrets.Put(job.Id, request.Secrets);
        db.Jobs.Add(job);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch
        {
            secrets.Remove(job.Id);
            throw;
        }

        if (!hostTool || db.Database.CurrentTransaction is null)
        {
            await assigner.TryAssignAsync(db, job, cancellationToken);
        }
        return JobMapping.ToContract(job);
    }

    private async Task<bool> IsManagedProjectOperationAsync(RunnerJobRequest request, CancellationToken ct)
    {
        if (!VpsTools.ProjectOperations.Contains(request.Tool) ||
            !request.Input.TryGetProperty("worktree_id", out var worktree) || worktree.ValueKind != JsonValueKind.String ||
            worktree.GetString() is not { } workspace ||
            (workspace != request.ManagedProjectId &&
                !(request.Tool is "fs.read" or "fs.write" && workspace == request.ManagedProjectId + "-artifacts") &&
                !(request.ManagedProjectId is { } projectId && TaskWorktreeId.IsForProject(projectId, workspace) &&
                  await projects.OwnsTaskWorktreeAsync(request.TenantId, request.ManagedProjectId!, workspace, ct))))
            return false;

        var project = await projects.GetAsync(request.TenantId, request.ManagedProjectId!, ct);
        return project?.VpsId is { } vpsId && await (
            from vps in db.Vps
            join token in db.EnrollmentTokens on vps.EnrollmentId equals token.Id
            where vps.Id == vpsId && vps.TenantId == request.TenantId && vps.Status == "running"
                  && vps.JobId == null && token.RunnerId == request.RunnerId
            select vps.Id).AnyAsync(ct);
    }

    public async Task<IReadOnlyList<string>> UnfinishedIdsAsync(string tenantId, string taskId, string tool, CancellationToken ct) =>
        await db.Jobs.AsNoTracking().Where(x => x.TenantId == tenantId && x.TaskId == taskId && x.Tool == tool &&
            (x.Status == JobStates.Queued || x.Status == JobStates.Assigned || x.Status == JobStates.Running))
            .Select(x => x.Id).ToListAsync(ct);

    public async Task<RunnerJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken)
    {
        var row = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken);
        return row is null ? null : JobMapping.ToContract(row);
    }

    public async Task<IReadOnlyList<RunnerJobEvent>> GetEventsAsync(
        string tenantId, string jobId, long afterSeq, CancellationToken cancellationToken)
    {
        var owned = await db.Jobs.AnyAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken);
        if (!owned)
        {
            return [];
        }

        var rows = await db.JobEvents.AsNoTracking()
            .Where(x => x.JobId == jobId && x.Seq > afterSeq)
            .OrderBy(x => x.Attempt).ThenBy(x => x.Seq)
            .Take(1000)
            .ToListAsync(cancellationToken);
        return rows.Select(JobMapping.ToContract).ToList();
    }

    public async Task<RunnerJob> WaitAsync(string tenantId, string jobId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var until = clock.GetUtcNow() + timeout;
        while (true)
        {
            var row = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken)
                ?? throw Problems.NotFound("Job not found");
            if (JobStates.IsFinished(row.Status) || clock.GetUtcNow() >= until)
            {
                return JobMapping.ToContract(row);
            }

            await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken);
        }
    }

    public async Task SendInputAsync(string tenantId, string jobId, JsonElement data, CancellationToken cancellationToken)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken)
            ?? throw Problems.NotFound("Job not found");
        if (!job.Interactive || !JobStates.IsActive(job.Status) || connections.Find(job.RunnerId) is not { } connection)
        {
            throw Problems.Conflict("job_not_running", "Job is not running", "The job cannot receive input now.");
        }

        await connection.SendAsync(new { Type = "job.input", JobId = job.Id, job.Attempt, Data = data }, cancellationToken);
    }

    public async Task CancelAsync(string tenantId, string jobId, string? reason, CancellationToken cancellationToken)
    {
        var job = await db.Jobs.SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Id == jobId, cancellationToken)
            ?? throw Problems.NotFound("Job not found");
        if (JobStates.IsFinished(job.Status))
        {
            return;
        }

        var connection = connections.Find(job.RunnerId);
        if (JobStates.IsActive(job.Status) && connection is not null)
        {
            await connection.SendAsync(new { Type = "job.cancel", JobId = job.Id, job.Attempt, Reason = reason }, cancellationToken);
            return;
        }

        job.Status = JobStates.Cancelled;
        job.FinishedAt = clock.GetUtcNow();
        secrets.Remove(job.Id);
        await db.SaveChangesAsync(cancellationToken);
    }

    private static DateTimeOffset TruncateToSeconds(DateTimeOffset value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
}

internal sealed class RunnerDirectory(RunnersDbContext db, RunnerConnections connections, IOptions<VpsOptions> vps, IProjectDirectory projects) : IRunnerDirectory
{
    public async Task<IReadOnlyList<RunnerSummary>> ListAsync(string tenantId, CancellationToken cancellationToken)
    {
        var platformIds = vps.Value.PlatformRunnerIds.Concat(await projects.BoundRunnerIdsAsync(tenantId, cancellationToken)).ToArray();
        var rows = await db.Runners.AsNoTracking().VisibleCandidates(tenantId)
            .Where(x => x.RevokedAt == null && x.Kind != RunnerProtocol.HostKind && x.Kind != RunnerProtocol.HandKind &&
                (x.TenantId != PlatformStationScope.OwnerId || platformIds.Contains(x.Id)))
            .OrderBy(x => x.Id).ToListAsync(cancellationToken);
        return rows.Select(x => new RunnerSummary(x.Id, x.TenantId, x.Name, x.Kind, connections.IsOnline(x.Id),
            JsonSerializer.Deserialize<string[]>(x.CapabilitiesJson) ?? [], x.MemTotalBytes, x.MemUsedBytes, x.IsPlatformStation())).ToList();
    }
}
