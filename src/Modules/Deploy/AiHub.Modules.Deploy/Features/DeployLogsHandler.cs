using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Deploy.Contracts;
using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Deploy.Features;

/// <summary>
/// Streams a deployment's log as server-sent events: <c>event: log</c> with <c>{id, ts, step, stream, line}</c> and, when the
/// deployment is over and everything was sent, <c>event: end</c> with <c>{status}</c>. <c>after</c> resumes after a log id.
/// </summary>
internal sealed class DeployLogsHandler(DeployDbContext db, DeployScope scope, TimeProvider clock)
{
    private const int Batch = 500;
    private static readonly TimeSpan PollEvery = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan KeepAlive = TimeSpan.FromSeconds(15);
    private static readonly string[] Active = [DeploymentStatuses.Queued, DeploymentStatuses.Building, DeploymentStatuses.Deploying];

    public async Task StreamAsync(HttpContext http, string projectId, string deploymentId, long after, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        if (!await db.Deployments.AsNoTracking().AnyAsync(x => x.TenantId == caller.TenantId && x.ProjectId == projectId && x.Id == deploymentId, ct))
        {
            throw Problems.NotFound("Deployment not found");
        }

        http.Response.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";
        await http.Response.StartAsync(ct);
        var lastSent = clock.GetUtcNow();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var status = await db.Deployments.AsNoTracking().Where(x => x.Id == deploymentId).Select(x => x.Status).SingleAsync(ct);
                var rows = await db.Logs.AsNoTracking().Where(x => x.DeploymentId == deploymentId && x.Id > after).OrderBy(x => x.Id).Take(Batch).ToListAsync(ct);
                foreach (var row in rows)
                {
                    after = row.Id;
                    await WriteAsync(http, row.Id, "log", new { id = row.Id, ts = row.At, step = row.Step, stream = row.Stream, line = row.Line }, ct);
                    lastSent = clock.GetUtcNow();
                }

                if (rows.Count == 0 && !Active.Contains(status))
                {
                    await WriteAsync(http, null, "end", new { status }, ct);
                    return;
                }

                if (rows.Count == 0 && clock.GetUtcNow() - lastSent > KeepAlive)
                {
                    lastSent = clock.GetUtcNow();
                    await http.Response.WriteAsync(": keep-alive\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }

                if (rows.Count < Batch)
                {
                    await Task.Delay(PollEvery, clock, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client left.
        }
    }

    private static async Task WriteAsync(HttpContext http, long? id, string name, object data, CancellationToken ct)
    {
        await http.Response.WriteAsync((id is null ? string.Empty : $"id: {id}\n") + $"event: {name}\ndata: {JsonSerializer.Serialize(data, Json.Options)}\n\n", ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
