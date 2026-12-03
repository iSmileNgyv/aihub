using System.Text.Json;
using Npgsql;

namespace AiHub.Host.Notifications;

internal sealed partial class NotificationWorker(NpgsqlDataSource db, NotificationStore store, NotificationClient client,
    IServiceScopeFactory scopes, NotificationOptions config, TimeProvider clock, ILogger<NotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var nextScan = DateTimeOffset.MinValue;
        var nextCleanup = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var now = clock.GetUtcNow();
                if (now >= nextScan)
                {
                    await store.MemoryAsync(config.MemoryAlertUsers, config.MemoryAlertThreshold, now, stoppingToken);
                    nextScan = now.AddMinutes(1);
                }
                if (now >= nextCleanup)
                {
                    await store.CleanupAsync(stoppingToken);
                    nextCleanup = now.AddHours(1);
                }
                foreach (var id in await store.DueCallbacksAsync(stoppingToken))
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await scope.ServiceProvider.GetRequiredService<NotificationCallbacks>().ProcessAsync(id, stoppingToken);
                }
                if (!await PublishAsync(stoppingToken))
                    await Task.Delay(TimeSpan.FromSeconds(2), clock, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception exception)
            {
                WorkerFailure(logger, exception.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), clock, stoppingToken);
            }
        }
    }

    private async Task<bool> PublishAsync(CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var notice = await NotificationStore.NextAsync(connection, transaction, ct);
        if (notice is null) return false;
        int status;
        try { status = await SendAsync(connection, transaction, notice, ct); }
        catch (Exception exception) when (!ct.IsCancellationRequested &&
            exception is HttpRequestException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            status = 503;
        }

        var now = clock.GetUtcNow();
        var success = status is >= 200 and < 300;
        var retry = !success && (status is 401 or 403 or 404 or 408 or 422 or 429 || status >= 500) &&
            notice.CreatedAt.AddHours(notice.Event == "approval_needed" ? 4 : 24) > now && notice.Attempts < 16;
        var state = success ? "sent" : retry ? "queued" : "dead";
        if (state == "dead") OutboxFailure(logger, notice.Event, status);
        var next = now.AddSeconds(Math.Min(900, 10 * Math.Pow(2, Math.Min(8, notice.Attempts))));
        await NotificationStore.RecordAttemptAsync(connection, transaction, notice, state,
            success ? null : FormattableString.Invariant($"notify_http_{status}"), next, ct);
        await transaction.CommitAsync(ct);
        return true;
    }

    private async Task<int> SendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, PendingNotice notice, CancellationToken ct)
    {
        var attachments = new List<string>();
        if (notice.Event == "task_result")
        {
            foreach (var file in await NotificationResults.ListAsync(connection, transaction, notice.Id, ct))
            {
                if (file.AttachmentId is { } existing)
                {
                    attachments.Add(existing);
                    continue;
                }
                var uploaded = await client.UploadAsync(file, ct);
                if (uploaded.Id is null) return uploaded.Status;
                await NotificationResults.SaveUploadAsync(connection, transaction, notice.Id, file.Part, uploaded.Id, ct);
                attachments.Add(uploaded.Id);
            }
        }
        return await client.SendNoticeAsync(notice, attachments, ct);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Notification integration worker failed ({FailureType}).")]
    private static partial void WorkerFailure(ILogger logger, string failureType);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification event {Event} stopped retrying after response {Status}.")]
    private static partial void OutboxFailure(ILogger logger, string @event, int status);
}
