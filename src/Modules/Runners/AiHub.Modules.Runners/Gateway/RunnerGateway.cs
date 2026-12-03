using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.Modules.Runners.Crypto;
using AiHub.Modules.Runners.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Runners.Gateway;

/// <summary>The runner WebSocket (<c>/runner/v1</c>): challenge, auth, ready, then the message loop.</summary>
internal sealed class RunnerGateway(
    IServiceScopeFactory scopes, RunnerConnections connections, HubKeys keys, RunnerNotifier notifier,
    IOptions<RunnerOptions> options, TimeProvider clock, ILogger<RunnerGateway> logger)
{
    private static readonly TimeSpan AuthTimeout = TimeSpan.FromSeconds(10);

    public async Task RunAsync(WebSocket socket, CancellationToken ct)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        await SendRawAsync(socket, new { Type = "challenge", Nonce = nonce, Protocol = RunnerProtocol.Version }, ct);

        using var authTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authTimeout.CancelAfter(AuthTimeout);
        JsonDocument? first;
        try
        {
            first = await ReceiveAsync(socket, authTimeout.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await CloseRawAsync(socket, RunnerProtocol.CloseCode.ProtocolError, "auth timeout");
            return;
        }

        if (first is null)
        {
            return;
        }

        using (first)
        {
            var runner = await AuthenticateAsync(first.RootElement, nonce, ct);
            if (runner.Row is null)
            {
                await CloseRawAsync(socket, runner.CloseCode, runner.CloseCode == RunnerProtocol.CloseCode.Unauthorized ? "unauthorized" : "protocol error");
                return;
            }

            await ServeAsync(socket, runner.Row, first.RootElement, ct);
        }
    }

    private async Task ServeAsync(WebSocket socket, RunnerRow row, JsonElement auth, CancellationToken ct)
    {
        var connection = new RunnerConnection(socket, row.Id, row.TenantId, clock);
        var capabilities = auth.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array
            ? caps.EnumerateArray().Select(x => x.GetString()).OfType<string>().ToArray()
            : [];
        connection.Capabilities = capabilities.ToHashSet(StringComparer.Ordinal);
        var version = auth.TryGetProperty("version", out var v) ? v.GetString() ?? row.Version : row.Version;

        var writer = Task.Run(() => connection.WriteLoopAsync(ct), CancellationToken.None);
        var previous = connections.Replace(connection);
        if (previous is not null)
        {
            await previous.CloseAsync(RunnerProtocol.CloseCode.Duplicate, "another connection opened for this runner");
        }

        try
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
                var now = clock.GetUtcNow();
                await db.Runners.Where(x => x.Id == row.Id).ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Version, version)
                    .SetProperty(x => x.CapabilitiesJson, JsonSerializer.Serialize(capabilities))
                    .SetProperty(x => x.LastSeenAt, now), ct);

                var active = await db.Jobs.Where(x => x.RunnerId == row.Id && (x.Status == JobStates.Assigned || x.Status == JobStates.Running))
                    .ToListAsync(ct);
                var lease = now.AddSeconds(options.Value.LeaseSeconds);
                var acked = new List<object>();
                foreach (var job in active)
                {
                    job.LeaseExpiresAt = lease;
                    var seq = await RunnerMessageProcessor.ContiguousSeqAsync(db, job.Id, job.Attempt, ct);
                    if (seq > 0)
                    {
                        acked.Add(new { JobId = job.Id, job.Attempt, Seq = seq });
                    }
                }

                await db.SaveChangesAsync(ct);
                await connection.SendAsync(new
                {
                    Type = "ready",
                    Leases = active.Select(j => new { JobId = j.Id, j.Attempt }).ToArray(),
                    Acked = acked.ToArray(),
                }, ct);

                // job.assign is idempotent: re-send anything the runner has not accepted yet, then drain the queue.
                var assigner = scope.ServiceProvider.GetRequiredService<JobAssigner>();
                foreach (var job in active.Where(j => j.Status == JobStates.Assigned))
                {
                    await connection.SendAsync(assigner.Build(job), ct);
                }

                var queued = await db.Jobs.Where(x => x.RunnerId == row.Id && x.Status == JobStates.Queued
                                                       && (x.NotBefore == null || x.NotBefore <= now)).OrderBy(x => x.CreatedAt).ToListAsync(ct);
                foreach (var job in queued)
                {
                    await assigner.TryAssignAsync(db, job, ct);
                }

                var fresh = await db.Runners.AsNoTracking().SingleAsync(x => x.Id == row.Id, ct);
                await notifier.StatusChangedAsync(fresh, true, ct);
            }

            await ReadLoopAsync(socket, connection, ct);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Connection ended.
        }
        finally
        {
            var current = connections.Remove(connection);
            await connection.CloseAsync((int)WebSocketCloseStatus.NormalClosure, "bye");
            await writer;
            if (current)
            {
                await MarkOfflineAsync(row.Id);
            }
        }
    }

    private async Task ReadLoopAsync(WebSocket socket, RunnerConnection connection, CancellationToken ct)
    {
        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            using var message = await ReceiveAsync(socket, ct);
            if (message is null)
            {
                return;
            }

            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<RunnerMessageProcessor>()
                    .ProcessAsync(connection, message.RootElement, ct);
            }
            catch (Exception exception) when (exception is not OperationCanceledException and not WebSocketException)
            {
                RunnerLog.MessageFailed(logger, exception, connection.RunnerId);
                await connection.SendAsync(new { Type = "error", Code = "internal", Message = "Message could not be processed." }, ct);
            }
        }
    }

    private async Task MarkOfflineAsync(string runnerId)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
            var now = clock.GetUtcNow();
            await db.Runners.Where(x => x.Id == runnerId).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAt, now));
            var row = await db.Runners.AsNoTracking().SingleAsync(x => x.Id == runnerId);
            await notifier.StatusChangedAsync(row, false, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            RunnerLog.OfflineNotRecorded(logger, exception, runnerId);
        }
    }

    /// <summary>Verifies <c>auth</c>; <c>Row</c> is null with the close code to use when it fails.</summary>
    private async Task<(RunnerRow? Row, int CloseCode)> AuthenticateAsync(JsonElement auth, string nonce, CancellationToken ct)
    {
        if (!auth.TryGetProperty("type", out var type) || type.GetString() != "auth"
            || !auth.TryGetProperty("runner_id", out var idElement) || idElement.ValueKind != JsonValueKind.String
            || !auth.TryGetProperty("signature", out var signature) || signature.ValueKind != JsonValueKind.String)
        {
            return (null, RunnerProtocol.CloseCode.ProtocolError);
        }

        var runnerId = idElement.GetString()!;
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
        var row = await db.Runners.AsNoTracking().SingleOrDefaultAsync(x => x.Id == runnerId, ct);
        if (row is null || row.RevokedAt is not null
            || !Ed25519.Verify(row.PublicKey, Jcs.SignedFields(nonce, runnerId), signature.GetString()!))
        {
            return (null, RunnerProtocol.CloseCode.Unauthorized);
        }

        await keys.LoadAsync(ct);
        return (row, 0);
    }

    private static async Task SendRawAsync(WebSocket socket, object message, CancellationToken ct) =>
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message, WireJson.Options), WebSocketMessageType.Text, true, ct);

    private static async Task CloseRawAsync(WebSocket socket, int code, string reason)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, timeout.Token);
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Already gone.
        }
    }

    /// <summary>Reads one text frame as JSON; null when the peer closed. Oversized or malformed frames end the session.</summary>
    private static async Task<JsonDocument?> ReceiveAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var stream = new MemoryStream();
            while (true)
            {
                var result = await socket.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return null;
                }

                stream.Write(buffer, 0, result.Count);
                if (stream.Length > RunnerProtocol.MaxFrameBytes)
                {
                    await CloseRawAsync(socket, RunnerProtocol.CloseCode.ProtocolError, "frame too large");
                    return null;
                }

                if (result.EndOfMessage)
                {
                    break;
                }
            }

            try
            {
                return JsonDocument.Parse(stream.ToArray());
            }
            catch (JsonException)
            {
                await CloseRawAsync(socket, RunnerProtocol.CloseCode.ProtocolError, "invalid json");
                return null;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }
}
