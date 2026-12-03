using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Plugins.Runtime;

internal sealed class PluginOptions
{
    public const string SectionName = "Plugins";

    /// <summary>Allow plain http plugin URLs (development and tests). Production plugins use https.</summary>
    public bool AllowInsecureHttp { get; set; }

    /// <summary>Allow loopback / private network addresses (development and tests); otherwise plugin traffic is blocked from reaching them.</summary>
    public bool AllowPrivateNetwork { get; set; }

    public int RetryDelayMs { get; set; } = 250;
    public int MaxResponseBytes { get; set; } = 1_048_576;
}

internal sealed record TransportResult(int Status, string? Body, string? Error, bool TimedOut, int DurationMs)
{
    public bool Ok => Status is >= 200 and < 300;
    public bool Retryable => Error is not null || TimedOut || Status >= 500;
}

/// <summary>Signs and sends the platform's calls to plugins. Own client: no shared retry/timeout policy, one deadline per call.</summary>
internal sealed class PluginTransport : IDisposable
{
    public const string SignatureHeader = "X-AiHub-Signature";
    private readonly HttpClient client;
    private readonly PluginOptions options;
    private readonly TimeProvider clock;

    public PluginTransport(IOptions<PluginOptions> options, TimeProvider clock)
    {
        this.options = options.Value;
        this.clock = clock;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectAsync,
        };
        client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static string Sign(string secret, long timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".");
        var message = new byte[prefix.Length + body.Length];
        prefix.CopyTo(message, 0);
        body.CopyTo(message.AsSpan(prefix.Length));
        var hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), message);
        return $"t={timestamp.ToString(System.Globalization.CultureInfo.InvariantCulture)},v1={Convert.ToHexStringLower(hash)}";
    }

    public async Task<TransportResult> PostAsync(string url, byte[] body, string signingSecret, IReadOnlyDictionary<string, string> headers, TimeSpan timeout,
        CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new ByteArrayContent(body) };
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
            request.Headers.TryAddWithoutValidation(SignatureHeader, Sign(signingSecret, clock.GetUtcNow().ToUnixTimeSeconds(), body));
            foreach (var (name, value) in headers)
            {
                request.Headers.TryAddWithoutValidation(name, value);
            }

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[options.MaxResponseBytes + 1];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), deadline.Token)) > 0)
            {
                read += n;
            }

            if (read > options.MaxResponseBytes)
            {
                return new TransportResult((int)response.StatusCode, null, "response_too_large", false, (int)watch.ElapsedMilliseconds);
            }

            return new TransportResult((int)response.StatusCode, Encoding.UTF8.GetString(buffer, 0, read), null, false, (int)watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new TransportResult(0, null, "timeout", true, (int)watch.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException or InvalidOperationException)
        {
            return new TransportResult(0, null, exception.GetBaseException().Message, false, (int)watch.ElapsedMilliseconds);
        }
    }

    public async Task<TransportResult> GetAsync(string url, TimeSpan timeout, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var response = await client.GetAsync(url, deadline.Token);
            var body = await response.Content.ReadAsStringAsync(deadline.Token);
            return new TransportResult((int)response.StatusCode, body.Length > options.MaxResponseBytes ? null : body,
                body.Length > options.MaxResponseBytes ? "response_too_large" : null, false, (int)watch.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new TransportResult(0, null, "timeout", true, (int)watch.ElapsedMilliseconds);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException or InvalidOperationException)
        {
            return new TransportResult(0, null, exception.GetBaseException().Message, false, (int)watch.ElapsedMilliseconds);
        }
    }

    public bool UrlAllowed(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && options.AllowInsecureHttp);

    private async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
        var allowed = addresses.Where(a => options.AllowPrivateNetwork || !IsPrivate(a)).ToArray();
        if (allowed.Length == 0)
        {
            throw new HttpRequestException("blocked_address: plugin traffic may not reach private or loopback addresses");
        }

        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(allowed, context.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    internal static bool IsPrivate(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast)
        {
            return true;
        }

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var bytes = address.GetAddressBytes();
            return (bytes[0] & 0xFE) == 0xFC;
        }

        var b = address.GetAddressBytes();
        return b[0] is 10 or 0 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254
            || b[0] == 100 && b[1] is >= 64 and <= 127;
    }

    public void Dispose() => client.Dispose();
}

/// <summary>Encrypts plugin secrets with the platform key ring (the same Data Protection ring the Models module uses).</summary>
internal sealed class PluginVault(IDataProtectionProvider protection)
{
    private const string SigningPurpose = "AiHub.Plugins.SigningSecret.v1";
    private const string SettingsPurpose = "AiHub.Plugins.Settings.v1";

    public string ProtectSigning(string tenantId, string installId, string secret) =>
        protection.CreateProtector(SigningPurpose, tenantId, installId).Protect(secret);

    public string UnprotectSigning(string tenantId, string installId, string protectedSecret) =>
        protection.CreateProtector(SigningPurpose, tenantId, installId).Unprotect(protectedSecret);

    public string ProtectSettings(string tenantId, string installId, string projectId, string json) =>
        protection.CreateProtector(SettingsPurpose, tenantId, installId, projectId).Protect(json);

    public string UnprotectSettings(string tenantId, string installId, string projectId, string protectedJson) =>
        protection.CreateProtector(SettingsPurpose, tenantId, installId, projectId).Unprotect(protectedJson);

    public static string NewSigningSecret() => "whsec_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
}
