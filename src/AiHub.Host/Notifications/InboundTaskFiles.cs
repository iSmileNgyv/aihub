using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Ids;
using Npgsql;

namespace AiHub.Host.Notifications;

internal sealed class InboundTaskFiles(NpgsqlDataSource db, IPrefixedIdGenerator ids, IHttpClientFactory clients,
    NotificationOptions config, TimeProvider clock, IServiceScopeFactory scopes)
{
    public IServiceScopeFactory ServiceScopes => scopes;

    public async Task<string?> StageAsync(NotificationCallback call, string tenant, string task, CancellationToken ct)
    {
        if (call.Attachments is not { Length: > 0 } attachments) return null;
        if (config.AttachmentDownloadUrl is null || config.CallbackSecrets.FirstOrDefault() is not { Length: >= 32 })
            throw Problems.BadRequest("attachments_unconfigured", "AI Hub attachment storage URL is not configured.");
        if (attachments.Sum(file => (long)file.Size) > 20 * 1024 * 1024)
            throw Problems.BadRequest("attachments_too_large", "Attachments exceed 20 MB.");

        var lines = new List<string> { "Attached files (download URLs expire in 2 hours):" };
        foreach (var file in attachments)
        {
            await using var read = db.CreateCommand("""
                select id from notifications_integration.task_attachment where callback_id = $1 and source_id = $2
                """);
            read.Parameters.AddWithValue(call.CallbackId);
            read.Parameters.AddWithValue(file.Id);
            var id = (string?)await read.ExecuteScalarAsync(ct) ?? await DownloadAsync(call, tenant, task, file, ct);
            var expires = clock.GetUtcNow().AddHours(2).ToUnixTimeSeconds();
            var url = FormattableString.Invariant($"{config.AttachmentDownloadUrl.TrimEnd('/')}/integrations/notifications/task-files/{id}?expires={expires}&signature={Sign(id, expires, config.CallbackSecrets[0])}");
            lines.Add($"- {file.Name.Replace('\n', ' ').Replace('\r', ' ')} ({file.Mime}): {url}");
        }
        return string.Join('\n', lines);
    }

    public async Task<IResult> DownloadByTokenAsync(HttpContext context, string id, long expires, string signature, CancellationToken ct)
    {
        if (!config.Enabled || expires < clock.GetUtcNow().ToUnixTimeSeconds() ||
            !config.CallbackSecrets.Where(secret => secret.Length >= 32).Any(secret => CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(Sign(id, expires, secret)), Encoding.ASCII.GetBytes(signature))))
            return Results.NotFound();
        await using var query = db.CreateCommand("select name, mime, bytes from notifications_integration.task_attachment where id = $1");
        query.Parameters.AddWithValue(id);
        await using var result = await query.ExecuteReaderAsync(ct);
        if (!await result.ReadAsync(ct)) return Results.NotFound();
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return Results.File((byte[])result.GetValue(2), result.GetString(1), result.GetString(0));
    }

    private async Task<string> DownloadAsync(NotificationCallback call, string tenant, string task,
        CallbackAttachment file, CancellationToken ct)
    {
        var source = new Uri(config.BaseUrl!, UriKind.Absolute);
        var publicOrigin = new Uri(config.AttachmentOrigin ?? config.BaseUrl!, UriKind.Absolute);
        if (!Uri.TryCreate(file.DownloadUrl, UriKind.Absolute, out var uri) || !publicOrigin.IsBaseOf(uri) ||
            uri.AbsolutePath != $"/v1/attachments/{Uri.EscapeDataString(file.Id)}" || uri.UserInfo.Length > 0)
            throw Problems.BadRequest("attachment_url_invalid", "Attachment URL is outside Notifications.");
        var localUri = new Uri(source, uri.PathAndQuery);
        using var client = clients.CreateClient(nameof(NotificationClient));
        using var response = await client.GetAsync(localUri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Notifications attachment fetch failed.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var bytes = new byte[file.Size + 1];
        await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
        var size = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, timeout.Token);
        if (size != file.Size || response.Content.Headers.ContentType?.MediaType != file.Mime)
            throw Problems.BadRequest("attachment_invalid", "Attachment size or media type changed.");

        await using var insert = db.CreateCommand("""
            insert into notifications_integration.task_attachment (id, owner_id, tenant_id, callback_id, source_id, task_id, name, mime, bytes)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
            on conflict (callback_id, source_id) do update set task_id = excluded.task_id returning id
            """);
        insert.Parameters.AddWithValue(ids.Create("att"));
        insert.Parameters.AddWithValue(call.Actor.UserId);
        insert.Parameters.AddWithValue(tenant);
        insert.Parameters.AddWithValue(call.CallbackId);
        insert.Parameters.AddWithValue(file.Id);
        insert.Parameters.AddWithValue(task);
        insert.Parameters.AddWithValue(file.Name);
        insert.Parameters.AddWithValue(file.Mime);
        insert.Parameters.AddWithValue(bytes[..size]);
        return (string)(await insert.ExecuteScalarAsync(ct))!;
    }

    private static string Sign(string id, long expires, string secret) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"aihub-task-file:{id}:{expires}"))));
}
