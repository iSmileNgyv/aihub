using AiHub.Modules.Projects.Contracts;
using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Features;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Runners.Contracts;
using Microsoft.AspNetCore.Http;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// Streams the compose logs of a project as server-sent events: <c>event: log</c> with <c>{ts, service, stream, line}</c>, then
/// <c>event: end</c> when the project is not running or the stream stops. The station follows the logs in one job
/// (<c>docker.compose.logs</c>); the job is cancelled when the client leaves.
/// </summary>
internal sealed class RuntimeLogsHandler(ProjectScope scope, IRunnerJobDispatcher dispatcher, RuntimeActionHandler runtime, TimeProvider clock, RuntimePlacement placement)
{
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan LeaveAfter = TimeSpan.FromHours(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task StreamAsync(HttpContext http, string id, int tail, string? service, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var row = await scope.GetAsync(caller, id, ct);
        if (service is not null && !service.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["service"] = ["Use a service name from the runtime status."] });
        }

        var target = row.RuntimeState == RuntimeStates.Stopped ? null : await placement.ResolveAsync(row, ct);
        var repository = RuntimeDetail.Parse(row.RuntimeDetailJson).Repository;
        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        await http.Response.StartAsync(ct);
        if (row.RuntimeState is RuntimeStates.Stopped)
        {
            await WriteAsync(http, "end", new { reason = "stopped" }, ct);
            return;
        }

        var compose = ProjectRuntimeNames.ComposeProject(row.Id);
        var job = await dispatcher.DispatchAsync(new RunnerJobRequest(caller.TenantId, target!.Id, "docker.compose.logs", JsonSerializer.SerializeToElement(new
        {
            project = compose,
            worktree_id = row.Id,
            file = repository?.File ?? ComposeGenerator.FilePath,
            profiles = repository?.Profiles ?? [],
            env_file = repository is null ? null : ComposeGenerator.EnvFilePath,
            services = service is null ? Array.Empty<string>() : [service],
            tail = Math.Clamp(tail, 0, 2000),
            follow = true,
            timeout_s = (int)LeaveAfter.TotalSeconds,
        }, Json), Timeout: LeaveAfter, Pinned: target.ProjectId is not null, ManagedProjectId: target.ProjectId), ct);
        long seq = 0;
        var touched = clock.GetUtcNow();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                foreach (var item in await dispatcher.GetEventsAsync(caller.TenantId, job.Id, seq, ct))
                {
                    seq = Math.Max(seq, item.Seq);
                    if (LogLines.Parse(item.Payload, compose) is { } line)
                    {
                        await WriteAsync(http, "log", new { ts = item.ReceivedAt, service = line.Service, stream = line.Stream, line = line.Text }, ct);
                    }
                }

                var current = await dispatcher.GetAsync(caller.TenantId, job.Id, ct);
                if (current is null || current.IsFinished)
                {
                    await WriteAsync(http, "end", new { reason = current?.Error?.Message ?? "finished" }, ct);
                    return;
                }

                if (clock.GetUtcNow() - touched > TimeSpan.FromSeconds(30))
                {
                    touched = clock.GetUtcNow();
                    await runtime.GetAsync(id, ct);
                    await http.Response.WriteAsync(": keep-alive\n\n", ct);
                }

                await Task.Delay(PollEvery, clock, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // The client left; the job is cancelled below.
        }
        finally
        {
            await dispatcher.CancelAsync(caller.TenantId, job.Id, "client left", CancellationToken.None);
        }
    }

    private static async Task WriteAsync(HttpContext http, string name, object data, CancellationToken ct)
    {
        await http.Response.WriteAsync($"event: {name}\ndata: {JsonSerializer.Serialize(data, Json)}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
