using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Pagination;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Tasks.Api.Features.Timeline;

internal sealed partial class TimelineEndpoints : IEndpoint
{
    private const string EventStream = "text/event-stream";
    private const string LastEventId = "Last-Event-ID";
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapGet(TaskRoutes.Item + "/events", ReadAsync)
            .RequireTaskPermission(TaskPermissions.Read).WithName("getTasksEvents");

    private static async Task<IResult> ReadAsync([FromRoute(Name = TaskRoutes.Id)] string id, string? cursor, int? limit,
        HttpContext http, TaskAccess access, TasksDbContext db, IServiceScopeFactory scopeFactory, TimeProvider clock,
        ILogger<TimelineEndpoints> logger, CancellationToken ct)
    {
        var caller = await access.CallerAsync(ct);
        var page = PageRequest.Create(cursor, limit);
        if (http.Request.GetTypedHeaders().Accept?.Any(item => item.Quality != 0 && item.MediaType == EventStream) == true)
        {
            var lastEventId = http.Request.Headers[LastEventId].FirstOrDefault();
            var after = string.IsNullOrWhiteSpace(lastEventId)
                ? TaskWire.ReadSequence(page.After)
                : await ReadEventSequenceAsync(db, id, lastEventId, ct);
            await StreamAsync(http.Response, caller, id, after, scopeFactory, clock, logger, ct);
            return TypedResults.Empty;
        }

        var rows = await ReadRowsAsync(db, id, TaskWire.ReadSequence(page.After), page.FetchSize, ct);
        return TypedResults.Ok(CursorPage.From(rows.Select(row => row.ToView()).ToList(), page.Limit, row => TaskWire.SequenceCursor(row.Seq)));
    }

    internal static Task<List<TaskEventRow>> ReadRowsAsync(TasksDbContext db, string id, long after, int limit, CancellationToken ct) =>
        db.Events.AsNoTracking().Where(row => row.TaskId == id && row.Seq > after)
            .OrderBy(row => row.Seq).Take(limit).ToListAsync(ct);

    internal static async Task<long> ReadEventSequenceAsync(TasksDbContext db, string taskId, string eventId, CancellationToken ct) =>
        await db.Events.AsNoTracking().Where(row => row.TaskId == taskId && row.Id == eventId)
            .Select(row => (long?)row.Seq).SingleOrDefaultAsync(ct) ?? 0;

    private static async Task StreamAsync(HttpResponse response, Subject caller, string id, long after,
        IServiceScopeFactory scopeFactory, TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        var lastSent = clock.GetTimestamp();
        while (!ct.IsCancellationRequested)
        {
            List<TaskEventRow> rows;
            TaskSaga task;
            TaskEventView? terminal = null;
            try
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                task = await scope.ServiceProvider.GetRequiredService<TaskAccess>().GetAsync(caller, id, ct);
                var auth = scope.ServiceProvider.GetRequiredService<IAuthorizer>();
                if (!await auth.CanAsync(caller, TaskPermissions.Read, new ResourceRef(TaskPermissions.Resource, id), ct))
                {
                    throw Problems.Forbidden("Forbidden", "You cannot read this task.");
                }

                var db = scope.ServiceProvider.GetRequiredService<TasksDbContext>();
                rows = await ReadRowsAsync(db, id, after, PageRequest.MaxLimit, ct);
                if (TaskWire.IsTerminal(task.Status) && after >= task.Sequence && rows.Count == 0)
                {
                    // The client may already have acknowledged the final persisted event.
                    var finalRow = await db.Events.AsNoTracking().SingleOrDefaultAsync(row =>
                        row.TaskId == id && row.Seq == task.Sequence && row.Kind == TaskEvents.Status, ct);
                    terminal = finalRow?.ToView() ?? new TaskEventView(string.Empty, task.Sequence,
                        task.FinishedAt ?? task.CreatedAt, TaskEvents.Status, TaskEvents.System,
                        JsonSerializer.SerializeToElement(new StatusData(task.Status, task.StopReason), TaskWire.Json));
                }
            }
            catch (ProblemException problem) when (response.HasStarted &&
                problem.Status is StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound)
            {
                await WriteFrameAsync(response, "stream_error", new { status = problem.Status }, null, ct);
                LogStreamEnded(logger, id, problem.Code, after);
                return;
            }

            if (!response.HasStarted)
            {
                response.ContentType = EventStream;
                response.Headers.CacheControl = "no-cache";
                response.Headers["X-Accel-Buffering"] = "no";
                await response.StartAsync(ct);
            }

            foreach (var row in rows)
            {
                var item = row.ToView();
                await WriteFrameAsync(response, item.Kind, item, item.Id, ct);
                after = row.Seq;
            }

            if (terminal is not null)
            {
                await WriteFrameAsync(response, terminal.Kind, terminal, terminal.Id, ct);
                LogTerminalStreamEnded(logger, id, task.Status, after);
                return;
            }

            if (TaskWire.IsTerminal(task.Status) && rows.LastOrDefault() is { Kind: TaskEvents.Status } last &&
                last.Seq == task.Sequence)
            {
                LogTerminalStreamEnded(logger, id, task.Status, after);
                return;
            }

            if (rows.Count > 0)
            {
                lastSent = clock.GetTimestamp();
            }
            else if (clock.GetElapsedTime(lastSent) >= HeartbeatInterval)
            {
                await response.WriteAsync(": keep-alive\n\n", ct);
                await response.Body.FlushAsync(ct);
                lastSent = clock.GetTimestamp();
            }

            if (rows.Count < PageRequest.MaxLimit)
            {
                await Task.Delay(PollInterval, clock, ct);
            }
        }
    }

    private static async Task WriteFrameAsync<T>(HttpResponse response, string kind, T data, string? id, CancellationToken ct)
    {
        var eventId = string.IsNullOrEmpty(id) ? "" : $"id: {id}\n";
        await response.WriteAsync($"{eventId}event: {kind}\ndata: {JsonSerializer.Serialize(data, TaskWire.Json)}\n\n", ct);
        await response.Body.FlushAsync(ct);
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Task event stream ended for {TaskId} with {Outcome} at sequence {Sequence}")]
    private static partial void LogTerminalStreamEnded(ILogger logger, string taskId, Domain.TaskStatus outcome, long sequence);

    [LoggerMessage(Level = LogLevel.Information, Message = "Task event stream ended for {TaskId} with {Outcome} at sequence {Sequence}")]
    private static partial void LogStreamEnded(ILogger logger, string taskId, string outcome, long sequence);
}
