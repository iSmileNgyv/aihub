using Npgsql;

namespace AiHub.Modules.Tasks.Application;

/// <summary>Serializes commands and runner steps for the same task across API and worker hosts.</summary>
internal sealed class ProjectTaskAdmission(NpgsqlDataSource dataSource)
{
    public async Task<T> RunAsync<T>(string taskId, Func<Task<T>> action, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@task, 0))", connection, transaction);
        command.Parameters.AddWithValue("task", $"tasks:task:{taskId}");
        await command.ExecuteNonQueryAsync(ct);
        return await action();
    }
}
