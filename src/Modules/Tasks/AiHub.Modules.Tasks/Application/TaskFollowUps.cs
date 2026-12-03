using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Wolverine;

namespace AiHub.Modules.Tasks.Application;

/// <summary>What the Repos module needs from tasks: send review notes back to the agent, and read test results as checks.</summary>
internal sealed class TaskFollowUps(TasksDbContext db, IMessageBus bus, ProjectTaskAdmission admission) : ITaskFollowUps
{
    public async Task SendAsync(Subject caller, string taskId, string content, CancellationToken cancellationToken)
    {
        await admission.RunAsync(taskId, async () =>
        {
            if (!await TaskAccess.OwnedBy(db, caller).AnyAsync(x => x.Id == taskId, cancellationToken))
                throw Problems.NotFound("Task not found");
            await bus.InvokeAsync(new SubmitTaskInput(taskId, content), cancellationToken);
            return true;
        }, cancellationToken);
    }

    public Task<bool> IsEditingAsync(string tenantId, string taskId, CancellationToken cancellationToken) =>
        db.Tasks.AsNoTracking().AnyAsync(x => x.TenantId == tenantId && x.Id == taskId && x.Execution != null &&
            (x.Status == Domain.TaskStatus.Queued || x.Status == Domain.TaskStatus.Running ||
             x.Status == Domain.TaskStatus.WaitingInput || x.Status == Domain.TaskStatus.WaitingApproval ||
             x.Status == Domain.TaskStatus.WaitingPlanApproval || x.Status == Domain.TaskStatus.Paused), cancellationToken);

    public async Task<IReadOnlyList<TaskCheck>> ChecksAsync(string tenantId, string taskId, CancellationToken cancellationToken)
    {
        var rows = await db.Tests.AsNoTracking().Where(x => x.TaskId == taskId).OrderByDescending(x => x.Id).Take(20).ToListAsync(cancellationToken);
        var checks = new Dictionary<string, TaskCheck>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            using var document = JsonDocument.Parse(row.Data);
            var data = document.RootElement;
            if (data.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = Text(data, "name") ?? Text(data, "suite") ?? "tests";
            var status = Text(data, "status") switch
            {
                "passed" or "pass" or "ok" => "passed",
                "failed" or "fail" or "error" => "failed",
                "running" => "running",
                _ => "pending",
            };
            checks.TryAdd(name, new TaskCheck(name, status, Text(data, "summary")));
        }

        return checks.Values.ToList();
    }

    private static string? Text(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
