using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Notifications;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Approvals.Features.DecideApproval;
using Microsoft.AspNetCore.Http;

namespace AiHub.Modules.Approvals.Features;

internal sealed class NotificationApprovalAction(DecideApprovalCommand command, IHttpContextAccessor context) : INotificationAction
{
    public bool Supports(string action) => action is "approval_approve" or "approval_reject";

    public async Task<NotificationReply> ExecuteAsync(string action, string id, string? text, JsonElement? payload,
        CancellationToken cancellationToken)
    {
        var row = await command.GetAsync(id, cancellationToken);
        await EndpointAuthorizationExtensions.EnsureAllowedAsync(context.HttpContext!, ApprovalPermissions.Decide,
            () => ValueTask.FromResult<ResourceRef?>(new ResourceRef(ApprovalPermissions.Resource, row.TaskId)));
        var decision = action == "approval_approve" ? DecisionRequest.Approve : DecisionRequest.Reject;
        await command.ExecuteAsync(id, new DecisionRequest(decision, null, null, null), cancellationToken);
        return new(UpdateMessage: decision == DecisionRequest.Approve ? "Approved" : "Rejected", RemoveActions: true);
    }
}
