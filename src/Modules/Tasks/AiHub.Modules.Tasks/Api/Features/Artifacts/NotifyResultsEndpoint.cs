using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Modules;
using AiHub.BuildingBlocks.Notifications;
using AiHub.Modules.Tasks.Application;
using AiHub.Modules.Tasks.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Tasks.Api.Features.Artifacts;

internal sealed class NotifyResultsEndpoint : IEndpoint
{
    private const int MaxBytes = 18 * 1024 * 1024;

    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost(TaskRoutes.Item + "/notification-results", QueueAsync)
            .RequireTaskPermission(TaskPermissions.ReadFiles)
            .WithName("postTaskNotificationResults");

    private static async Task<IResult> QueueAsync([FromRoute(Name = TaskRoutes.Id)] string id, HttpRequest request,
        ICurrentUser user, TaskAccess access, IEnumerable<INotificationResults> results, CancellationToken ct)
    {
        var queue = results.SingleOrDefault() ?? throw Problems.NotFound("Task result delivery is unavailable");
        var task = await access.GetAsync(id, ct);
        var key = request.Headers[HeaderNames.IdempotencyKey].ToString();
        if (key.Length is < 8 or > 128) throw Problems.BadRequest("invalid_idempotency_key", "An Idempotency-Key is required.");
        if (!request.HasFormContentType || request.ContentLength is > MaxBytes + 65536)
            throw Problems.BadRequest("invalid_attachments", "Upload files as multipart form data.");
        request.HttpContext.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>()?.SetLimit(MaxBytes + 65536);
        var form = await request.ReadFormAsync(ct);
        if (form.Files.Count is < 1 or > 6 || form.Files.Any(file => file.Length is <= 0 or > MaxBytes ||
            string.IsNullOrWhiteSpace(file.FileName) || file.FileName.Length > 120 ||
            !System.Net.Http.Headers.MediaTypeHeaderValue.TryParse(file.ContentType, out _)) ||
            form.Files.Sum(file => file.Length) > MaxBytes)
            throw Problems.BadRequest("invalid_attachments", "Upload up to six files totaling 18 MB or less.");

        var attachments = new List<NotificationResultFile>(form.Files.Count);
        foreach (var file in form.Files)
        {
            var bytes = new byte[(int)file.Length];
            await using var input = file.OpenReadStream();
            await input.ReadExactlyAsync(bytes, ct);
            attachments.Add(new(file.FileName, file.ContentType, bytes));
        }
        await queue.QueueAsync(task.TenantId, user.UserId, task.Id, task.ProjectId, key, attachments, ct);
        return Results.Accepted();
    }
}

internal static class RequestSize
{
    public static void SetLimit(this Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature feature, long size)
    {
        if (!feature.IsReadOnly) feature.MaxRequestBodySize = size;
    }
}
