using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace AiHub.Modules.Runners.Gateway;

internal static class WireJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}

/// <summary>An authenticated runner WebSocket. All writes go through one queue so frames never interleave.</summary>
internal sealed class RunnerConnection
{
    private readonly WebSocket socket;
    private readonly Channel<string> outbound = Channel.CreateBounded<string>(new BoundedChannelOptions(1024)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait,
    });

    private long lastReceivedTicks;
    private long lastPingTicks;
    private long lastMetricTicks;
    private int closed;

    public RunnerConnection(WebSocket socket, string runnerId, string tenantId, TimeProvider clock)
    {
        this.socket = socket;
        RunnerId = runnerId;
        TenantId = tenantId;
        lastReceivedTicks = clock.GetUtcNow().UtcTicks;
    }

    public string RunnerId { get; }
    public string TenantId { get; }
    public IReadOnlySet<string> Capabilities { get; set; } = new HashSet<string>();

    public DateTimeOffset LastReceived => new(Interlocked.Read(ref lastReceivedTicks), TimeSpan.Zero);

    public void Touch(DateTimeOffset now) => Interlocked.Exchange(ref lastReceivedTicks, now.UtcTicks);

    /// <summary>True when the hub should send its own periodic <c>ping</c>.</summary>
    public bool PingDue(DateTimeOffset now, TimeSpan interval)
    {
        var last = Interlocked.Read(ref lastPingTicks);
        if (now.UtcTicks - last < interval.Ticks)
        {
            return false;
        }

        Interlocked.Exchange(ref lastPingTicks, now.UtcTicks);
        return true;
    }

    public bool MetricDue(DateTimeOffset now, TimeSpan interval)
    {
        var last = Interlocked.Read(ref lastMetricTicks);
        if (now.UtcTicks - last < interval.Ticks)
        {
            return false;
        }

        Interlocked.Exchange(ref lastMetricTicks, now.UtcTicks);
        return true;
    }

    public ValueTask SendAsync(object message, CancellationToken ct) =>
        outbound.Writer.WriteAsync(JsonSerializer.Serialize(message, WireJson.Options), ct);

    /// <summary>Drains the queue to the socket until it is completed or the socket fails.</summary>
    public async Task WriteLoopAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var text in outbound.Reader.ReadAllAsync(ct))
            {
                await socket.SendAsync(Encoding.UTF8.GetBytes(text), WebSocketMessageType.Text, true, ct);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // The read loop notices the broken socket and ends the session.
        }
    }

    public async Task CloseAsync(int code, string reason)
    {
        if (Interlocked.Exchange(ref closed, 1) == 1)
        {
            return;
        }

        outbound.Writer.TryComplete();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                await socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, timeout.Token);
            }
        }
        catch (Exception exception) when (exception is WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // Already gone.
        }
    }
}

/// <summary>Live runner connections of this process (one per runner id).</summary>
internal sealed class RunnerConnections
{
    private readonly ConcurrentDictionary<string, RunnerConnection> byRunner = new(StringComparer.Ordinal);

    public IEnumerable<RunnerConnection> All => byRunner.Values;

    public bool IsOnline(string runnerId) => byRunner.ContainsKey(runnerId);

    public RunnerConnection? Find(string runnerId) => byRunner.GetValueOrDefault(runnerId);

    /// <summary>Registers <paramref name="connection"/> and returns the connection it replaced, if any.</summary>
    public RunnerConnection? Replace(RunnerConnection connection)
    {
        RunnerConnection? previous = null;
        byRunner.AddOrUpdate(connection.RunnerId, connection, (_, existing) =>
        {
            previous = existing;
            return connection;
        });
        return previous;
    }

    /// <summary>Removes the connection when it is still the current one; false when a newer one replaced it.</summary>
    public bool Remove(RunnerConnection connection) =>
        byRunner.TryRemove(new KeyValuePair<string, RunnerConnection>(connection.RunnerId, connection));
}
