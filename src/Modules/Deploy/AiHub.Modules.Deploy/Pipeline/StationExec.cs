using System.Text.Json;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Runners.Contracts;

namespace AiHub.Modules.Deploy.Pipeline;

internal sealed class StepFailedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

internal sealed record ExecResult(int ExitCode, IReadOnlyList<string> Lines);

/// <summary>
/// Runs a shell command on the station (<c>exec.run</c>) and copies its output lines into the deployment log while it runs,
/// so the live log stream shows them within a second.
/// </summary>
internal sealed class StationExec(IRunnerJobDispatcher dispatcher, DeployDbContext db, TimeProvider clock)
{
    private const int MaxLineLength = 2000;
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(400);
    private static readonly JsonSerializerOptions Snake = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    public const string EnvSecret = "env_file";

    public async Task<ExecResult> RunAsync(
        DeploymentRow deployment, string runnerId, string worktreeId, string step, string command, TimeSpan timeout,
        string? envFile = null, CancellationToken ct = default)
    {
        var input = new Dictionary<string, object>
        {
            ["worktree_id"] = worktreeId,
            ["command"] = command,
            ["timeout_s"] = (int)timeout.TotalSeconds,
            ["create_worktree"] = true,
        };
        if (envFile is not null)
        {
            input["secret_env"] = new Dictionary<string, string> { ["AIHUB_ENV_FILE"] = EnvSecret };
        }

        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(
            deployment.TenantId, runnerId, "exec.run", JsonSerializer.SerializeToElement(input, Snake), Timeout: timeout + TimeSpan.FromSeconds(30),
            Secrets: envFile is null ? null : new Dictionary<string, string> { [EnvSecret] = envFile }), ct);
        var lines = new List<string>();
        long seq = 0;
        try
        {
            while (true)
            {
                seq = await CopyAsync(deployment, job.Id, step, seq, lines, ct);
                var current = await dispatcher.GetAsync(deployment.TenantId, job.Id, ct);
                if (current is null || current.IsFinished)
                {
                    await CopyAsync(deployment, job.Id, step, seq, lines, ct);
                    job = current ?? job;
                    break;
                }

                await Task.Delay(PollEvery, clock, ct);
            }
        }
        catch (OperationCanceledException)
        {
            await dispatcher.CancelAsync(deployment.TenantId, job.Id, "deployment cancelled", CancellationToken.None);
            throw;
        }

        if (job.Status != RunnerJobStatus.Succeeded)
        {
            throw new StepFailedException(job.Error?.Code ?? job.Status.ToString().ToLowerInvariant(), job.Error?.Message ?? $"The station job ended as {job.Status}.");
        }

        var exit = job.Output is { ValueKind: JsonValueKind.Object } output && output.TryGetProperty("exit_code", out var code) && code.TryGetInt32(out var value) ? value : 0;
        return new ExecResult(exit, lines);
    }

    public async Task<string?> ReadAsync(DeploymentRow deployment, string runnerId, string worktreeId, string path, CancellationToken ct)
    {
        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(deployment.TenantId, runnerId, "fs.read",
            JsonSerializer.SerializeToElement(new { worktree_id = worktreeId, path }, Snake), Timeout: TimeSpan.FromSeconds(60)), ct);
        job = await dispatcher.WaitAsync(deployment.TenantId, job.Id, TimeSpan.FromSeconds(90), ct);
        return job.Status == RunnerJobStatus.Succeeded && job.Output is { ValueKind: JsonValueKind.Object } output
            && output.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String ? content.GetString() : null;
    }

    public async Task WriteAsync(DeploymentRow deployment, string runnerId, string worktreeId, string path, string content, CancellationToken ct)
    {
        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(deployment.TenantId, runnerId, "fs.write",
            JsonSerializer.SerializeToElement(new { worktree_id = worktreeId, path, content }, Snake), Timeout: TimeSpan.FromSeconds(60)), ct);
        job = await dispatcher.WaitAsync(deployment.TenantId, job.Id, TimeSpan.FromSeconds(90), ct);
        if (job.Status != RunnerJobStatus.Succeeded)
        {
            throw new StepFailedException(job.Error?.Code ?? "write_failed", job.Error?.Message ?? "Writing a file on the station failed.");
        }
    }

    public async Task AppendAsync(DeploymentRow deployment, string step, string stream, string line, CancellationToken ct)
    {
        db.Logs.Add(new DeployLogRow { DeploymentId = deployment.Id, Step = step, Stream = stream, Line = Cut(line), At = clock.GetUtcNow() });
        await db.SaveChangesAsync(ct);
    }

    private async Task<long> CopyAsync(DeploymentRow deployment, string jobId, string step, long after, List<string> lines, CancellationToken ct)
    {
        var events = await dispatcher.GetEventsAsync(deployment.TenantId, jobId, after, ct);
        if (events.Count == 0)
        {
            return after;
        }

        foreach (var item in events)
        {
            after = Math.Max(after, item.Seq);
            var payload = item.Payload;
            var source = payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("event", out var inner) && inner.ValueKind == JsonValueKind.Object ? inner : payload;
            if (source.ValueKind != JsonValueKind.Object || !source.TryGetProperty("text", out var text) || text.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var stream = source.TryGetProperty("stream", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString()! : "stdout";
            var line = text.GetString() ?? string.Empty;
            lines.Add(line);
            db.Logs.Add(new DeployLogRow { DeploymentId = deployment.Id, Step = step, Stream = stream, Line = Cut(line), At = item.ReceivedAt });
        }

        deployment.LeaseUntil = clock.GetUtcNow().AddMinutes(30);
        await db.SaveChangesAsync(ct);
        return after;
    }

    private static string Cut(string line) => line.Length <= MaxLineLength ? line : line[..MaxLineLength];
}
