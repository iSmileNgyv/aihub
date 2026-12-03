using Microsoft.Extensions.Logging;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.WorkItems.Domain;
using AiHub.Modules.WorkItems.Features;
using AiHub.Modules.WorkItems.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace AiHub.Modules.WorkItems.Scheduling;

/// <summary>A durable timer (Wolverine scheduled message): at <paramref name="RunAt"/> the work item's agent starts.</summary>
internal sealed record StartScheduledWorkItem(string TenantId, string WorkItemId, int Version, DateTimeOffset RunAt);

/// <summary>Container so the handler can be a public nested type, which Wolverine's explicit type inclusion requires.</summary>
internal static class ScheduledStart
{
    public sealed class ScheduledStartHandler
    {
        /// <summary>
        /// Creates the agent task for a due work item (same path as the AI panel, as the item's reporter) and links it. A recurring
        /// schedule queues its next occurrence. Stale timers (schedule edited, auto-start off, not an agent) do nothing.
        /// </summary>
        public static async Task Handle(StartScheduledWorkItem message, WorkItemsDbContext db, StatusStore statuses, ITaskLauncher launcher,
            WorkItemService service, IMessageContext bus, CancellationToken ct)
        {
            var row = await db.WorkItems.SingleOrDefaultAsync(x => x.TenantId == message.TenantId && x.Id == message.WorkItemId, ct);
            var schedule = row is null ? null : Schedules.Read(row);
            if (row is null || row.ScheduleVersion != message.Version || !ScheduleMath.ShouldAutoStart(row.AssigneeType, schedule))
            {
                return;
            }

            var book = await statuses.LoadAsync(row.TenantId, ct);
            var recurring = row.ScheduleRecurrence is not null;
            if (StatusCategories.IsClosed(book.For(row).Category) && !recurring)
            {
                return;
            }

            var input = string.IsNullOrWhiteSpace(row.Description) ? row.Title : row.Title + "\n\n" + row.Description;
            try
            {
                var task = await launcher.LaunchAsync(Subject.ForUser(row.TenantId, row.ReporterId),
                    new TaskLaunch(row.AssigneeId!, input, row.ProjectId, ResourceIds: row.ResourceIds), ct);
                row.TaskId = task.Id;
                row.PullRequestId = null;
                service.MoveTo(row, book.ByKey(StatusKeys.InProgress));
                service.Record(row, row.AssigneeId!, "auto_started", new { task_id = task.Id, run_at = message.RunAt }, Assignees.Agent);
            }
            catch (ProblemException exception)
            {
                service.Record(row, row.AssigneeId!, "auto_start_failed", new { code = exception.Code, message = exception.Message }, Assignees.Agent);
            }

            var next = ScheduleMath.NextAfter(schedule!, message.RunAt);
            row.ScheduleNextRunAt = next;
            if (next is { } at)
            {
                await bus.ScheduleAsync(message with { RunAt = at }, at);
            }

            await db.SaveChangesAsync(ct);
        }
    }
}
