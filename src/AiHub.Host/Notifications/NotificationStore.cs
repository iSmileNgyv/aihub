using AiHub.BuildingBlocks.Notifications;
using Npgsql;

namespace AiHub.Host.Notifications;

internal sealed class NotificationStore(NpgsqlDataSource db)
{
    public async Task InitializeAsync(CancellationToken ct)
    {
        using var resource = typeof(NotificationStore).Assembly.GetManifestResourceStream("AiHub.Host.Notifications.Schema.sql")
            ?? throw new InvalidOperationException("Notification integration schema resource is missing.");
        using var reader = new StreamReader(resource);
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("select pg_advisory_xact_lock(987650109);\n" + await reader.ReadToEndAsync(ct),
            connection, transaction);
        await command.ExecuteNonQueryAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public async Task<string[]> DueCallbacksAsync(CancellationToken ct)
    {
        await using var query = db.CreateCommand("""
            select id from notifications_integration.inbox where not completed and payload is not null and due_at <= now()
            order by due_at, id limit 10
            """);
        await using var result = await query.ExecuteReaderAsync(ct);
        var ids = new List<string>();
        while (await result.ReadAsync(ct)) ids.Add(result.GetString(0));
        return [.. ids];
    }

    public static async Task<PendingNotice?> NextAsync(NpgsqlConnection connection, NpgsqlTransaction tx, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("""
            select id, event, user_id, tenant_id, resource_id, project_id, outcome, attempts, created_at
            from notifications_integration.outbox where state = 'queued' and next_attempt_at <= now()
            order by next_attempt_at, created_at limit 1 for update skip locked
            """, connection, tx);
        await using var result = await query.ExecuteReaderAsync(ct);
        if (!await result.ReadAsync(ct)) return null;
        return new(result.GetString(0), result.GetString(1), result.GetString(2), Optional(result, 3), result.GetString(4),
            Optional(result, 5), Optional(result, 6), result.GetInt32(7), result.GetFieldValue<DateTimeOffset>(8));
    }

    public static async Task RecordAttemptAsync(NpgsqlConnection connection, NpgsqlTransaction tx, PendingNotice notice,
        string state, string? error, DateTimeOffset next, CancellationToken ct)
    {
        await using var update = new NpgsqlCommand("""
            update notifications_integration.outbox set state = $2, error_code = $3, next_attempt_at = $4, attempts = attempts + 1
            where id = $1
            """, connection, tx);
        update.Parameters.AddWithValue(notice.Id);
        update.Parameters.AddWithValue(state);
        update.Parameters.AddWithValue(NpgsqlTypes.NpgsqlDbType.Text, (object?)error ?? DBNull.Value);
        update.Parameters.AddWithValue(next);
        await update.ExecuteNonQueryAsync(ct);
    }

    public async Task MemoryAsync(string[] users, double threshold, DateTimeOffset now, CancellationToken ct)
    {
        if (users.Length == 0 || threshold is <= 0 or > 1) return;
        await using var command = db.CreateCommand("""
            insert into notifications_integration.outbox (id, event, user_id, tenant_id, resource_id, outcome)
            select concat('server_memory:', runner.id, ':', member.user_id, ':', $3), 'server_memory',
                member.user_id, runner.tenant_id, runner.id, 'high'
            from runners.runners runner
            join tenancy.members member on runner.tenant_id = member.tenant_id and member.status = 'Active'
            where runner.revoked_at is null and runner.last_seen_at >= $4 and runner.load_mem >= $1 and member.user_id = any($2)
            on conflict do nothing
            """);
        command.Parameters.AddWithValue(threshold);
        command.Parameters.AddWithValue(users);
        command.Parameters.AddWithValue(now.ToUnixTimeSeconds() / 3600);
        command.Parameters.AddWithValue(now.AddMinutes(-5));
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task CleanupAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            delete from notifications_integration.outbox where created_at < now() - interval '30 days';
            delete from notifications_integration.inbox where created_at < now() - interval '30 days';
            delete from notifications_integration.task_attachment attachment
            where created_at < now() - interval '1 day' and not exists (
                select 1 from tasks.tasks task where task."Id" = attachment.task_id and task."TenantId" = attachment.tenant_id);
            delete from notifications_integration.task_attachment where created_at < now() - interval '30 days';
            """);
        await command.ExecuteNonQueryAsync(ct);
    }

    public static string? Optional(NpgsqlDataReader reader, int index) => reader.IsDBNull(index) ? null : reader.GetString(index);

    public static async Task LockAsync(NpgsqlConnection connection, string key, bool acquire, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(acquire
            ? "select pg_advisory_lock(hashtextextended($1, 0))"
            : "select pg_advisory_unlock(hashtextextended($1, 0))", connection);
        command.Parameters.AddWithValue(key);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<string?> TenantAsync(string user, CancellationToken ct)
    {
        await using var command = db.CreateCommand("select tenant_id from notifications_integration.user_tenant where user_id = $1");
        command.Parameters.AddWithValue(user);
        return (string?)await command.ExecuteScalarAsync(ct);
    }

    public async Task ChooseTenantAsync(string user, string tenant, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            insert into notifications_integration.user_tenant (user_id, tenant_id) values ($1, $2)
            on conflict (user_id) do update set tenant_id = excluded.tenant_id
            """);
        command.Parameters.AddWithValue(user);
        command.Parameters.AddWithValue(tenant);
        await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task FinishCallbackAsync(NpgsqlConnection connection, string id, NotificationReply reply,
        CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            update notifications_integration.inbox set completed = true, payload = null, reply = $2::jsonb where id = $1
            """, connection);
        command.Parameters.AddWithValue(id);
        command.Parameters.AddWithValue(NotificationOptions.Serialize(reply));
        await command.ExecuteNonQueryAsync(ct);
    }
}
