using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AiHub.Modules.Runners.Crypto;
using AiHub.Modules.Tenancy.Tests;

namespace AiHub.Modules.Runners.Tests;

/// <summary>A scripted station: enrolls over HTTP and speaks the runner protocol over the in-memory test server.</summary>
internal sealed class FakeRunner(AiHubApiFactory factory) : IAsyncDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    private WebSocket? socket;

    public string RunnerId { get; private set; } = string.Empty;
    public string TenantId { get; private set; } = string.Empty;
    public string PrivateKey { get; private set; } = string.Empty;
    public string HubSigningKey { get; private set; } = string.Empty;
    public string[] Capabilities { get; init; } = ["fs.tree", "exec.run"];
    public int? CloseCode => (int?)socket?.CloseStatus;

    public void CopyIdentity(FakeRunner other)
    {
        RunnerId = other.RunnerId;
        TenantId = other.TenantId;
        PrivateKey = other.PrivateKey;
        HubSigningKey = other.HubSigningKey;
    }

    public static async Task<FakeRunner> EnrollAsync(AiHubApiFactory factory, TestUser owner, string tenantId, string[]? capabilities = null)
    {
        var token = await CreateTokenAsync(owner, tenantId);
        return await EnrollWithTokenAsync(factory, token, "station", capabilities);
    }

    public static async Task<FakeRunner> EnrollWithTokenAsync(AiHubApiFactory factory, string token, string kind, string[]? capabilities)
    {
        var runner = capabilities is null ? new FakeRunner(factory) : new FakeRunner(factory) { Capabilities = capabilities };
        var (privateKey, publicKey) = Ed25519.Generate();
        runner.PrivateKey = privateKey;
        using var client = factory.CreateClient();
        using var response = await client.PostAsJsonAsyncCompat("/runner/v1/enroll", new
        {
            enroll_token = token,
            public_key = publicKey,
            kind,
            version = "0.1.0",
            capabilities = runner.Capabilities,
            host = new { os = "linux", arch = "x86_64", hostname = "vps-1" },
        });
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.True(response.IsSuccessStatusCode, body.GetRawText());
        runner.RunnerId = body.GetProperty("runner_id").GetString()!;
        runner.TenantId = body.GetProperty("tenant_id").GetString()!;
        runner.HubSigningKey = body.GetProperty("hub_signing_key").GetString()!;
        return runner;
    }

    public static async Task<string> CreateTokenAsync(TestUser owner, string tenantId)
    {
        var (status, body) = await owner.CallAsync(HttpMethod.Post, "/api/v1/runners/enrollments", new { kind = "station", name = "VPS" }, tenantId);
        Assert.Equal(System.Net.HttpStatusCode.Created, status);
        return body.GetProperty("enroll_token").GetString()!;
    }

    /// <summary>Opens the socket, answers the challenge and returns the first server frame (<c>ready</c> on success).</summary>
    public async Task<JsonElement> ConnectAsync(string? signWith = null, string? runnerId = null)
    {
        var client = factory.Server.CreateWebSocketClient();
        socket = await client.ConnectAsync(new Uri("ws://localhost/runner/v1"), CancellationToken.None);
        var challenge = await ReceiveAsync();
        Assert.Equal("challenge", challenge.GetProperty("type").GetString());
        var nonce = challenge.GetProperty("nonce").GetString()!;
        var id = runnerId ?? RunnerId;
        await SendAsync(new
        {
            type = "auth",
            runner_id = id,
            signature = Ed25519.Sign(signWith ?? PrivateKey, Jcs.SignedFields(nonce, id)),
            version = "0.1.0",
            capabilities = Capabilities,
            load = new { running = 0, cpu = 0.1, mem = 0.2, disk_free = 1000 },
        });
        return await ReceiveAsync();
    }

    public async Task SendAsync(object message)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message);
        await socket!.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
    }

    /// <summary>Next JSON frame; a Close frame is returned as <c>{"type":"__close","code":n}</c>.</summary>
    public async Task<JsonElement> ReceiveAsync()
    {
        using var timeout = new CancellationTokenSource(Wait);
        var buffer = new byte[64 * 1024];
        using var stream = new MemoryStream();
        while (true)
        {
            var result = await socket!.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                return JsonDocument.Parse($$"""{"type":"__close","code":{{(int)(result.CloseStatus ?? 0)}}}""").RootElement.Clone();
            }

            stream.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
            {
                return JsonDocument.Parse(stream.ToArray()).RootElement.Clone();
            }
        }
    }

    /// <summary>Reads frames until one of <paramref name="type"/> arrives (skips hub pings and similar).</summary>
    public async Task<JsonElement> ReceiveTypeAsync(string type)
    {
        for (var i = 0; i < 20; i++)
        {
            var frame = await ReceiveAsync();
            if (frame.GetProperty("type").GetString() == type)
            {
                return frame;
            }
        }

        throw new InvalidOperationException($"No '{type}' frame arrived.");
    }

    public bool VerifyAssignment(JsonElement assign)
    {
        var input = Jcs.Canonicalize(assign.GetProperty("input"));
        var payload = Jcs.SignedFields(
            assign.GetProperty("job_id").GetString()!, assign.GetProperty("attempt").GetInt32().ToString(System.Globalization.CultureInfo.InvariantCulture),
            assign.GetProperty("tool").GetString()!, Jcs.Sha256Hex(input), assign.GetProperty("deadline").GetString()!);
        return Ed25519.Verify(HubSigningKey, payload, assign.GetProperty("sig").GetString()!);
    }

    public async Task DropAsync()
    {
        using var connection = socket;
        socket = null;
        if (connection is not { State: WebSocketState.Open }) return;

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await connection.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", timeout.Token);
        }
        catch (IOException exception) when (exception.InnerException is ObjectDisposedException)
        {
            // The TestServer peer may have disposed its transport after a replacement connected.
        }
    }

    public async ValueTask DisposeAsync() => await DropAsync();
}

internal static class HttpClientCompat
{
    public static Task<HttpResponseMessage> PostAsJsonAsyncCompat(this HttpClient client, string url, object body) =>
        client.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"));
}
