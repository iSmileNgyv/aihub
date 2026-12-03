using System.Security.Cryptography;
using System.Text;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Notifications;
using Npgsql;

namespace AiHub.Host.Notifications;

internal sealed record QueuedResultFile(int Part, string Name, string Mime, byte[] Bytes, string? AttachmentId);

internal sealed class NotificationResults(NpgsqlDataSource db) : INotificationResults
{
    public async Task QueueAsync(string tenantId, string userId, string taskId, string? projectId, string idempotencyKey,
        IReadOnlyList<NotificationResultFile> files, CancellationToken cancellationToken)
    {
        var id = "task_result:" + Digest(Encoding.UTF8.GetBytes($"{tenantId}:{taskId}:{userId}:{idempotencyKey}"));
        var digests = files.Select(file => $"{file.Name}\n{file.Mime}\n{Digest(file.Content)}").ToArray();
        await using var connection = await db.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var insert = new NpgsqlCommand("""
            insert into notifications_integration.outbox (id, event, user_id, tenant_id, resource_id, project_id)
            values ($1, 'task_result', $2, $3, $4, $5) on conflict do nothing
            """, connection, transaction);
        insert.Parameters.AddWithValue(id);
        insert.Parameters.AddWithValue(userId);
        insert.Parameters.AddWithValue(tenantId);
        insert.Parameters.AddWithValue(taskId);
        insert.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)projectId ?? DBNull.Value);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) == 0)
        {
            await using var existing = new NpgsqlCommand("""
                select digest from notifications_integration.result_file where notice_id = $1 order by part
                """, connection, transaction);
            existing.Parameters.AddWithValue(id);
            await using var reader = await existing.ExecuteReaderAsync(cancellationToken);
            var known = new List<string>();
            while (await reader.ReadAsync(cancellationToken)) known.Add(reader.GetString(0));
            if (!known.SequenceEqual(digests, StringComparer.Ordinal))
                throw Problems.Conflict("idempotency_conflict", "This idempotency key is already used for other files");
            return;
        }
        for (var part = 0; part < files.Count; part++)
        {
            var file = files[part];
            await using var write = new NpgsqlCommand("""
                insert into notifications_integration.result_file (notice_id, part, digest, name, mime, bytes)
                values ($1, $2, $3, $4, $5, $6)
                """, connection, transaction);
            write.Parameters.AddWithValue(id);
            write.Parameters.AddWithValue(part);
            write.Parameters.AddWithValue(digests[part]);
            write.Parameters.AddWithValue(file.Name);
            write.Parameters.AddWithValue(file.Mime);
            write.Parameters.AddWithValue(file.Content);
            await write.ExecuteNonQueryAsync(cancellationToken);
        }
        await transaction.CommitAsync(cancellationToken);
    }

    public static async Task<QueuedResultFile[]> ListAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string id, CancellationToken ct)
    {
        await using var read = new NpgsqlCommand("""
            select part, name, mime, bytes, attachment_id from notifications_integration.result_file where notice_id = $1 order by part
            """, connection, tx);
        read.Parameters.AddWithValue(id);
        await using var reader = await read.ExecuteReaderAsync(ct);
        var files = new List<QueuedResultFile>();
        while (await reader.ReadAsync(ct))
            files.Add(new(reader.GetInt32(0), reader.GetString(1), reader.GetString(2), (byte[])reader.GetValue(3),
                NotificationStore.Optional(reader, 4)));
        return [.. files];
    }

    public static async Task SaveUploadAsync(NpgsqlConnection connection, NpgsqlTransaction tx, string id, int part,
        string attachment, CancellationToken ct)
    {
        await using var update = new NpgsqlCommand("""
            update notifications_integration.result_file set attachment_id = $3, bytes = ''::bytea where notice_id = $1 and part = $2
            """, connection, tx);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(part);
        update.Parameters.AddWithValue(attachment);
        await update.ExecuteNonQueryAsync(ct);
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
