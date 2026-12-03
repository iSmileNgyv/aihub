using Dapper;
using Npgsql;

namespace AiHub.BuildingBlocks.Idempotency;

/// <summary>Outcome of trying to claim an idempotency key.</summary>
internal enum ClaimResult
{
    /// <summary>The key is ours; the request must be executed.</summary>
    Claimed,

    /// <summary>Same key, same request: a stored response exists.</summary>
    Completed,

    /// <summary>Same key, same request: the first attempt is still running.</summary>
    InProgress,

    /// <summary>Same key was used for a different request.</summary>
    Mismatch,
}

internal sealed record StoredResponse(int StatusCode, string? ContentType, byte[] Body);

/// <summary>Postgres-backed idempotency records (schema <c>platform</c>).</summary>
internal sealed class IdempotencyStore(NpgsqlDataSource dataSource, TimeProvider clock)
{
    public const string Schema = "platform";
    public const string Table = "idempotency_keys";
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    private const int StateInProgress = 0;
    private const int StateCompleted = 1;

    public const string CreateSql = $"""
        CREATE SCHEMA IF NOT EXISTS {Schema};
        CREATE TABLE IF NOT EXISTS {Schema}.{Table} (
            scope          text        NOT NULL,
            key            text        NOT NULL,
            request_hash   text        NOT NULL,
            state          integer     NOT NULL,
            status_code    integer     NULL,
            content_type   text        NULL,
            response_body  bytea       NULL,
            created_at     timestamptz NOT NULL,
            PRIMARY KEY (scope, key)
        );
        CREATE INDEX IF NOT EXISTS ix_{Table}_created_at ON {Schema}.{Table} (created_at);
        """;

    /// <summary>Atomically claims the key (an expired record is taken over).</summary>
    public async Task<(ClaimResult Result, StoredResponse? Response)> ClaimAsync(
        string scope, string key, string requestHash, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        await using var connection = await dataSource.OpenConnectionAsync(ct);

        var claim = $"""
            INSERT INTO {Schema}.{Table} (scope, key, request_hash, state, created_at)
            VALUES (@scope, @key, @hash, {StateInProgress}, @now)
            ON CONFLICT (scope, key) DO UPDATE
              SET request_hash = @hash, state = {StateInProgress}, status_code = NULL,
                  content_type = NULL, response_body = NULL, created_at = @now
              WHERE {Schema}.{Table}.created_at < @expiry
            RETURNING 1
            """;
        var claimed = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            claim, new { scope, key, hash = requestHash, now, expiry = now - Retention }, cancellationToken: ct));
        if (claimed is not null)
        {
            return (ClaimResult.Claimed, null);
        }

        var select = $"""
            SELECT request_hash AS RequestHash, state AS State, status_code AS StatusCode,
                   content_type AS ContentType, response_body AS Body
            FROM {Schema}.{Table} WHERE scope = @scope AND key = @key
            """;
        var row = await connection.QuerySingleOrDefaultAsync<Row>(
            new CommandDefinition(select, new { scope, key }, cancellationToken: ct));
        if (row is null)
        {
            // Deleted between the two statements (failed first attempt): treat as in progress, client retries.
            return (ClaimResult.InProgress, null);
        }

        if (!string.Equals(row.RequestHash, requestHash, StringComparison.Ordinal))
        {
            return (ClaimResult.Mismatch, null);
        }

        return row.State == StateCompleted
            ? (ClaimResult.Completed, new StoredResponse(row.StatusCode ?? 200, row.ContentType, row.Body ?? []))
            : (ClaimResult.InProgress, null);
    }

    public async Task CompleteAsync(string scope, string key, StoredResponse response, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition($"""
            UPDATE {Schema}.{Table}
            SET state = {StateCompleted}, status_code = @status, content_type = @contentType, response_body = @body
            WHERE scope = @scope AND key = @key
            """,
            new { scope, key, status = response.StatusCode, contentType = response.ContentType, body = response.Body },
            cancellationToken: ct));
    }

    /// <summary>Releases a claimed key after a failed attempt so the client can retry.</summary>
    public async Task ReleaseAsync(string scope, string key, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(
            $"DELETE FROM {Schema}.{Table} WHERE scope = @scope AND key = @key",
            new { scope, key }, cancellationToken: ct));
    }

    public async Task EnsureSchemaAsync(CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition(CreateSql, cancellationToken: ct));
    }

    private sealed record Row(string RequestHash, int State, int? StatusCode, string? ContentType, byte[]? Body);
}
