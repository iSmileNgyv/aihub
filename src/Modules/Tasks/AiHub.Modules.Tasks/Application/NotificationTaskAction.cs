using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Notifications;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tasks.Domain;
using Microsoft.AspNetCore.Http;
using TaskStatus = AiHub.Modules.Tasks.Domain.TaskStatus;

namespace AiHub.Modules.Tasks.Application;

internal sealed class NotificationTaskAction(TaskAccess access, TaskCommands commands, IHttpContextAccessor context) : INotificationAction
{
    public bool Supports(string action) => action is "task_accept" or "task_reject" or "task_status" or "task_input";

    public async Task<NotificationReply> ExecuteAsync(string action, string id, string? text, JsonElement? payload,
        CancellationToken cancellationToken)
    {
        var task = await access.GetAsync(id, cancellationToken);
        var permission = action == "task_status" ? TaskPermissions.Read : TaskPermissions.Input;
        await EndpointAuthorizationExtensions.EnsureAllowedAsync(context.HttpContext!, permission,
            () => ValueTask.FromResult<ResourceRef?>(new ResourceRef(TaskPermissions.Resource, id)));
        if (action == "task_status") return new(Toast: $"Task {id}: {JsonNamingPolicy.SnakeCaseLower.ConvertName(task.Status.ToString())}");
        if (action == "task_input")
        {
            if (string.IsNullOrWhiteSpace(text)) throw Problems.BadRequest("text_required", "A task message is required.");
            if (task.LatestInput != text) await commands.ChangeAsync(id, new SubmitTaskInput(id, text), cancellationToken);
            return new(Toast: "Task input received.");
        }
        if (task.Status != TaskStatus.Succeeded || task.ReadState().Review != ExecutionState.ReviewPending)
            throw Problems.Conflict("task_review_stale", "Task review is already resolved");
        var accepted = action == "task_accept";
        await commands.ChangeAsync(id, new ReviewTask(id, accepted ? ReviewDecisions.Accept : ReviewDecisions.Reject), cancellationToken);
        return new(UpdateMessage: accepted ? "Task changes accepted" : "Task changes rejected", RemoveActions: true);
    }
}
