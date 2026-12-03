using System.Buffers;
using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Notifications;
using AiHub.Modules.Tasks.Contracts;
using Npgsql;

namespace AiHub.Host.Notifications;

internal sealed partial class NotificationCallbacks(NpgsqlDataSource db, NotificationStore store, NotificationClient client,
    NotificationOptions config, TimeProvider clock, InboundTaskFiles files, ILogger<NotificationCallbacks> logger)
{
    private static readonly SearchValues<char> UlidCharacters = SearchValues.Create("0123456789ABCDEFGHJKMNPQRSTVWXYZ");

    public async Task<IResult> ReceiveAsync(HttpContext http, CancellationToken ct)
    {
        if (!config.Enabled || config.CallbackSecrets.Length == 0) return Results.NotFound();
        var body = await ReadBodyAsync(http.Request, ct);
        if (body is null) return Results.BadRequest();
        var signature = http.Request.Headers["X-Notify-Signature"].ToString();
        if (!Verify(body, signature, config.CallbackSecrets, clock.GetUtcNow())) return Results.Unauthorized();

        NotificationCallback call;
        try { call = NotificationOptions.Read<NotificationCallback>(body); }
        catch (JsonException) { return Results.BadRequest(); }
        if (!Valid(call) || call.CallbackId != http.Request.Headers[HeaderNames.IdempotencyKey].ToString())
            return Results.BadRequest();

        var key = call.Kind == "action" ? $"{call.NotificationId}:{call.Action!.Id}" : call.CallbackId;
        await using var connection = await db.OpenConnectionAsync(ct);
        await NotificationStore.LockAsync(connection, $"notify:callback:{key}", true, ct);
        try
        {
            var previous = await ReadReceiptAsync(connection, call.CallbackId, key, ct);
            if (previous is { } receipt)
            {
                if (receipt.User != call.Actor.UserId) return Results.Conflict();
                if (receipt.Completed) return Results.Ok(receipt.Reply is { } reply
                    ? NotificationOptions.Read<NotificationReply>(reply) : new NotificationReply());
                if (receipt.Payload is not null) return Results.Accepted();
            }
            else
            {
                // Slow PR operations and attachment downloads run from an inbox so they do not hold the callback request open.
                var queued = call.Attachments is { Length: > 0 } || call.Action?.Id == "pr_merge" ||
                    (call.Kind == "text" && call.CorrelationId?.StartsWith("pr:", StringComparison.Ordinal) == true);
                await InsertAsync(connection, call, key, queued ? body : null, ct);
                if (queued) return Results.Accepted();
            }

            try
            {
                var reply = await DispatchAsync(http, call, ct);
                await NotificationStore.FinishCallbackAsync(connection, call.CallbackId, reply, ct);
                return Results.Ok(reply);
            }
            catch (ProblemException problem) when (problem.Status is >= 400 and < 500)
            {
                var reply = new NotificationReply(Toast: problem.Title);
                await NotificationStore.FinishCallbackAsync(connection, call.CallbackId, reply, ct);
                return problem.Status == 409 ? Results.Conflict() : Results.Ok(reply);
            }
        }
        finally { await NotificationStore.LockAsync(connection, $"notify:callback:{key}", false, CancellationToken.None); }
    }

    public async Task ProcessAsync(string id, CancellationToken ct)
    {
        await using var connection = await db.OpenConnectionAsync(ct);
        await NotificationStore.LockAsync(connection, $"notify:processing:{id}", true, ct);
        try
        {
            var receipt = await ReadReceiptAsync(connection, id, id, ct);
            if (receipt is not { Completed: false, Payload: { } raw } existing) return;
            var call = NotificationOptions.Read<NotificationCallback>(raw);
            NotificationReply reply;
            if (existing.Reply is { } recorded) reply = NotificationOptions.Read<NotificationReply>(recorded);
            else
            {
                var http = new DefaultHttpContext();
                await using var scope = PrepareScope(http);
                try { reply = await DispatchAsync(http, call, ct); }
                catch (ProblemException exception) when (exception.Status is >= 400 and < 500)
                {
                    reply = new(Toast: exception.Title, UpdateMessage: exception.Title, RemoveActions: exception.Status == 409);
                    CallbackFailure(logger, id, exception.Code);
                }
                catch (Exception exception) when (!ct.IsCancellationRequested &&
                    exception is HttpRequestException or IOException or OperationCanceledException)
                {
                    await DelayAsync(connection, id, ct);
                    return;
                }
                await WriteReplyAsync(connection, id, reply, ct);
            }
            if (call.NotificationId is { } notification)
            {
                int status;
                try { status = await client.PatchAsync(notification, reply, ct); }
                catch (Exception exception) when (!ct.IsCancellationRequested &&
                    exception is HttpRequestException or OperationCanceledException)
                {
                    status = 503;
                }
                if (status is >= 500 or 401 or 429)
                {
                    await DelayAsync(connection, id, ct);
                    return;
                }
            }
            await NotificationStore.FinishCallbackAsync(connection, id, reply, ct);
        }
        finally { await NotificationStore.LockAsync(connection, $"notify:processing:{id}", false, CancellationToken.None); }
    }

    private async Task<NotificationReply> DispatchAsync(HttpContext http, NotificationCallback call, CancellationToken ct)
    {
        if (call.Kind == "link_changed") return new();
        var user = call.Actor.UserId;
        var tenant = call.Actor.TenantId;
        string? text = call.Text;
        string? id = null;
        string? action = null;
        if (call.Kind == "action" && call.Action is { } clicked)
        {
            action = clicked.Id;
            var payload = clicked.Payload;
            id = payload is { ValueKind: JsonValueKind.Object } && payload.Value.TryGetProperty("id", out var value) &&
                value.ValueKind == JsonValueKind.String ? value.GetString() : null;
            if (action is "approval_approve" or "approval_reject" or "pr_merge" or "task_accept" or "task_reject" && !clicked.Confirmed)
                throw Problems.BadRequest("confirmation_required", "Confirmation is required.");
        }
        else if (call.Kind == "command" && call.Command is { } command)
        {
            if (command.Name == "hub_tenant") tenant = command.Args?.Trim();
            else if (command.Name == "hub_task")
            {
                action = "task_status";
                id = command.Args?.Trim();
            }
            else if (command.Name == "hub_input" && command.Args is { } args)
            {
                var parts = args.Split(' ', 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2) (action, id, text) = ("task_input", parts[0], parts[1]);
            }
        }
        else if (call.Kind == "text" && call.CorrelationId?.Split(':') is ["pr", var selectedTenant, var pr])
        {
            (action, tenant, id) = ("pr_changes_text", selectedTenant, pr);
        }

        tenant ??= await store.TenantAsync(user, ct) ?? config.DefaultTenantId;
        http.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new(TokenClaims.Subject, user), new(TokenClaims.Locale, call.Actor.Locale ?? "az")], "notifications-hmac"));
        http.Request.Headers.Remove(HeaderNames.Tenant);
        if (!string.IsNullOrWhiteSpace(tenant)) http.Request.Headers[HeaderNames.Tenant] = tenant;
        var callerTenant = (await http.RequestServices.GetRequiredService<ICurrentTenant>().GetAsync(ct)).TenantId;

        if (call.Command?.Name == "hub_tenant")
        {
            await store.ChooseTenantAsync(user, callerTenant, ct);
            return new(Toast: "Tenant selected.");
        }
        if (action is not null)
        {
            if (id is not { Length: > 0 and <= 128 } || id.Any(char.IsWhiteSpace))
                throw Problems.BadRequest("resource_required", "Supply the task, approval, or pull request ID.");
            var handler = http.RequestServices.GetServices<INotificationAction>().SingleOrDefault(item => item.Supports(action))
                ?? throw Problems.BadRequest("unknown_action", "Unknown notification action.");
            return await handler.ExecuteAsync(action, id, text, call.Action?.Payload, ct);
        }
        if (call.Kind != "text") return new(Toast: "Use /hub_task, /hub_input or /hub_tenant.");
        if (config.DefaultAgentId is not { } agent)
            return new(Toast: "Ask the AI Hub administrator to configure a bot agent.");
        var launcher = http.RequestServices.GetRequiredService<ITaskLauncher>();
        var taskId = $"{AiHub.BuildingBlocks.Ids.TaskWorktreeId.TaskIdPrefix}_{call.CallbackId[3..]}";
        var attachments = await files.StageAsync(call, callerTenant, taskId, ct);
        var prompt = string.Join("\n\n", new[] { text, attachments }.Where(value => !string.IsNullOrWhiteSpace(value)));
        if (prompt.Length == 0) return new();
        var task = await launcher.LaunchAsync(AiHub.BuildingBlocks.Authorization.Subject.ForUser(callerTenant, user),
            new TaskLaunch(agent, prompt, config.DefaultProjectId, TaskId: taskId), ct);
        return new(Toast: $"Task queued: {task.Id}");
    }

    private CallbackScope PrepareScope(HttpContext http)
    {
        var scope = files.ServiceScopes.CreateAsyncScope();
        http.RequestServices = scope.ServiceProvider;
        http.Request.Method = "POST";
        http.Request.Path = "/integrations/notifications/callback";
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = http;
        return new CallbackScope(scope, accessor);
    }

    private sealed class CallbackScope(AsyncServiceScope scope, IHttpContextAccessor accessor) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            accessor.HttpContext = null;
            await scope.DisposeAsync();
        }
    }

    private static bool Valid(NotificationCallback call) =>
        call is { SchemaVersion: 1, System: "aihub", CallbackId.Length: 29, Actor.UserId.Length: > 0 and <= 128 } &&
        call.CallbackId.StartsWith("cb_", StringComparison.Ordinal) &&
        call.CallbackId.AsSpan(3).IndexOfAnyExcept(UlidCharacters) < 0 &&
        call.Actor.TenantId is not { Length: > 64 } && call.Text is not { Length: > 4000 } &&
        (call.Attachments is null || call.Attachments.Length <= 6 && call.Attachments.All(file =>
            file is { Id.Length: > 0 and <= 64, Name.Length: > 0 and <= 120, Mime.Length: > 0 and <= 120, Size: > 0 and <= 20971520, DownloadUrl.Length: > 0 and <= 2048 })) &&
        (call.Kind switch
        {
            "action" => call.NotificationId is { Length: > 0 and <= 64 } && call.Action?.Id is { Length: > 0 and <= 32 },
            "command" => call.Command?.Name is { Length: > 0 and <= 32 } && call.Command.Args is not { Length: > 2000 },
            "text" => call.Text is not null,
            "link_changed" => true,
            _ => false
        });

    internal static bool Verify(string body, string header, IEnumerable<string> secrets, DateTimeOffset at)
    {
        var parts = header.Split(',');
        if (parts.Length != 2 || !parts[0].StartsWith("t=", StringComparison.Ordinal) ||
            !parts[1].StartsWith("v1=", StringComparison.Ordinal) ||
            !long.TryParse(parts[0].AsSpan(2), NumberStyles.None, CultureInfo.InvariantCulture, out var time) ||
            time < at.ToUnixTimeSeconds() - 300 || time > at.ToUnixTimeSeconds() + 300)
            return false;
        var payload = Encoding.UTF8.GetBytes($"{parts[0][2..]}.{body}");
        var actual = Encoding.ASCII.GetBytes(parts[1][3..]);
        return secrets.Where(secret => secret.Length >= 32).Any(secret =>
        {
            var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), payload));
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), actual);
        });
    }

    private static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        const int maximum = 32 * 1024;
        if (request.ContentLength > maximum) return null;
        var bytes = new byte[maximum + 1];
        var total = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        if (total > maximum) return null;
        try { return new UTF8Encoding(false, true).GetString(bytes, 0, total); }
        catch (DecoderFallbackException) { return null; }
    }

    private static async Task<(bool Completed, string User, string? Payload, string? Reply)?> ReadReceiptAsync(
        NpgsqlConnection connection, string id, string key, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            select completed, user_id, payload::text, reply::text from notifications_integration.inbox
            where id = $1 or action_key = $2 limit 1
            """, connection);
        query.Parameters.AddWithValue(id);
        query.Parameters.AddWithValue(key);
        await using var result = await query.ExecuteReaderAsync(ct);
        return await result.ReadAsync(ct)
            ? (result.GetBoolean(0), result.GetString(1), NotificationStore.Optional(result, 2), NotificationStore.Optional(result, 3))
            : null;
    }

    private static async Task InsertAsync(NpgsqlConnection connection, NotificationCallback call, string key, string? body, CancellationToken ct)
    {
        await using var insert = new NpgsqlCommand("""
            insert into notifications_integration.inbox (id, action_key, user_id, payload) values ($1, $2, $3, $4::jsonb)
            """, connection);
        insert.Parameters.AddWithValue(call.CallbackId);
        insert.Parameters.AddWithValue(key);
        insert.Parameters.AddWithValue(call.Actor.UserId);
        insert.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)body ?? DBNull.Value);
        await insert.ExecuteNonQueryAsync(ct);
    }

    private static async Task WriteReplyAsync(NpgsqlConnection connection, string id, NotificationReply reply, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("update notifications_integration.inbox set reply = $2::jsonb where id = $1", connection);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(NotificationOptions.Serialize(reply));
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task DelayAsync(NpgsqlConnection connection, string id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            update notifications_integration.inbox set attempts = attempts + 1,
                due_at = now() + make_interval(secs => least(60, (5 * power(2, least(attempts, 4)))::int)),
                completed = attempts >= 14, payload = case when attempts >= 14 then null else payload end
            where id = $1
            """, connection);
        command.Parameters.AddWithValue(id);
        await command.ExecuteNonQueryAsync(ct);
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Notification callback {Callback} failed with {Code}.")]
    private static partial void CallbackFailure(ILogger logger, string callback, string code);
}
