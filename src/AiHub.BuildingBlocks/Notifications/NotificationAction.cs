using System.Text.Json;

namespace AiHub.BuildingBlocks.Notifications;

/// <summary>Executes an already authenticated callback as its linked user through module authorization.</summary>
public interface INotificationAction
{
    bool Supports(string action);
    Task<NotificationReply> ExecuteAsync(string action, string id, string? text, JsonElement? payload, CancellationToken cancellationToken);
}

public sealed record NotificationReply(string? Toast = null, string? UpdateMessage = null, bool RemoveActions = false,
    AwaitingNotificationText? AwaitingText = null);
public sealed record AwaitingNotificationText(int TtlSeconds, string CorrelationId);

public sealed record NotificationResultFile(string Name, string Mime, byte[] Content);

/// <summary>Queues files generated for a task's owner for Notifications delivery.</summary>
public interface INotificationResults
{
    Task QueueAsync(string tenantId, string userId, string taskId, string? projectId, string idempotencyKey,
        IReadOnlyList<NotificationResultFile> files, CancellationToken cancellationToken);
}
