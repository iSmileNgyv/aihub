using AiHub.Modules.Repos.Vcs;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Notifications;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Features;
using AiHub.Modules.Repos.Persistence;
using Microsoft.AspNetCore.Http;

namespace AiHub.Modules.Repos.PullRequests;

internal sealed class NotificationPullRequestAction(ICurrentTenant tenant, ICurrentUser user, PullRequestService requests,
    RepoDirectory repos, IHttpContextAccessor context) : INotificationAction
{
    public bool Supports(string action) => action is "pr_merge" or "pr_changes" or "pr_changes_text";

    public async Task<NotificationReply> ExecuteAsync(string action, string id, string? text, JsonElement? payload,
        CancellationToken cancellationToken)
    {
        var tenantId = (await tenant.GetAsync(cancellationToken)).TenantId;
        var row = await requests.GetAsync(tenantId, id, cancellationToken);
        await EndpointAuthorizationExtensions.EnsureAllowedAsync(context.HttpContext!, ProjectPermissions.PullRequestsMerge,
            () => ValueTask.FromResult<ResourceRef?>(new ResourceRef(ProjectPermissions.Resource, row.ProjectId)));
        if (row.State != PullRequestStates.Open) throw Problems.Conflict("pull_request_stale", "Pull request is already resolved");
        if (action == "pr_changes")
            return new(Toast: "Reply with the changes you need.", AwaitingText: new(900, $"pr:{tenantId}:{id}"));
        if (action == "pr_changes_text")
        {
            if (string.IsNullOrWhiteSpace(text)) throw Problems.BadRequest("text_required", "Write what should change.");
            if (!row.ChangesRequested) await requests.RequestChangesAsync(Subject.ForUser(tenantId, user.UserId), row, text.Trim(), cancellationToken);
            return new(Toast: "Changes requested.");
        }
        var repo = await repos.ResolveAsync(tenantId, row.ProjectId, null, cancellationToken);
        await requests.MergeAsync(repo, row, repo.Engine.MergeMethods[0], cancellationToken);
        return new(UpdateMessage: "Pull request merged", RemoveActions: true);
    }
}
