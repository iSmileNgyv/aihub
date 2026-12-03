using System.Net;
using System.Security.Cryptography;
using System.Text;
using AiHub.Modules.Projects.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Runtime;

/// <summary>
/// Maps a project to its preview host label and back: <c>prj-01abc…</c> is the project's app, <c>prj-01abc…--8080</c> is a port that one of
/// its containers publishes on the server (a wildcard certificate covers one label only, hence the label form).
/// </summary>
internal static class PreviewHosts
{
    public static string Label(string projectId, int? port = null) =>
        projectId.ToLowerInvariant().Replace('_', '-') + (port is { } p ? "--" + p.ToString(System.Globalization.CultureInfo.InvariantCulture) : "");

    public static string Url(string projectId, string domain, int? port = null) => $"https://{Label(projectId, port)}.{domain}/";

    /// <summary>Whether the host is anything below the preview domain (the gateway answers all of them; none falls through to the hub).</summary>
    public static bool IsPreviewHost(string host, string domain) => host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    public static (string ProjectId, int? Port)? Parse(string host, string domain)
    {
        var suffix = "." + domain;
        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return null;
        var label = host[..^suffix.Length];
        int? port = null;
        var split = label.LastIndexOf("--", StringComparison.Ordinal);
        if (split >= 0)
        {
            var digits = label[(split + 2)..];
            if (digits.Length is 0 or > 5 || !digits.All(char.IsAsciiDigit) || digits[0] == '0' || int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture) is not (>= 1 and <= 65535))
                return null;
            port = int.Parse(digits, System.Globalization.CultureInfo.InvariantCulture);
            label = label[..split];
        }
        return label.StartsWith("prj-", StringComparison.OrdinalIgnoreCase) && label.Length > 4 && label.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')
            ? ("prj_" + label[4..].ToUpperInvariant(), port) : null;
    }

    /// <summary>The project of an app preview host; port hosts are not app hosts.</summary>
    public static string? ProjectId(string host, string domain) => Parse(host, domain) is { Port: null } parsed ? parsed.ProjectId : null;

    /// <summary>Tokens are bound to the host kind and port too, so an app session never opens a container port (and the reverse).</summary>
    public static string Scope(string projectId, int? port) => port is { } p ? $"{projectId}#{p}" : projectId;
}

/// <summary>Signed, expiring tokens: a one-shot <c>enter</c> token (minted for the logged-in hub user) and the <c>session</c> cookie it buys.</summary>
internal sealed class PreviewTokens(IOptions<PreviewOptions> options, IConfiguration configuration, TimeProvider clock)
{
    public const string Enter = "enter";
    public const string Session = "session";

    public string Issue(string purpose, string projectId, TimeSpan ttl)
    {
        var payload = $"{purpose}|{projectId}|{clock.GetUtcNow().Add(ttl).ToUnixTimeSeconds()}";
        return Base64(Encoding.UTF8.GetBytes(payload)) + "." + Base64(Sign(payload));
    }

    public bool Verify(string? token, string purpose, string projectId)
    {
        if (token is not { Length: > 0 and < 600 } || token.Split('.') is not [var body, var signature]) return false;
        try
        {
            var payload = Encoding.UTF8.GetString(Unbase64(body));
            if (!CryptographicOperations.FixedTimeEquals(Sign(payload), Unbase64(signature))) return false;
            return payload.Split('|') is [var p, var id, var exp] && p == purpose && id == projectId &&
                long.TryParse(exp, out var seconds) && clock.GetUtcNow().ToUnixTimeSeconds() < seconds;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private byte[] Sign(string payload)
    {
        var key = options.Value.SigningKey ?? configuration["Runners:HubSigningKey"] ?? "";
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes("aihub-preview-gateway|" + key));
        return hmac.ComputeHash(Encoding.UTF8.GetBytes(payload));
    }

    private static string Base64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] Unbase64(string text)
    {
        var value = text.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(value.PadRight(value.Length + (4 - value.Length % 4) % 4, '='));
    }
}

/// <summary>
/// The generic preview gateway for projects running on a VPS. Requests for <c>&lt;project&gt;.&lt;Preview:Domain&gt;</c> are proxied to the
/// VPS's tunnel (<see cref="PreviewOptions.Tunnels"/>) after the hub login has been proven: the workspace asks <c>POST
/// /projects/{id}/preview/access</c> (bearer-authorised) for a one-shot <c>enter</c> URL, the gateway swaps it for a host-only session cookie.
/// Frame-blocking headers of the project are rewritten so only the hub can embed the page.
/// </summary>
internal static class PreviewGateway
{
    public const string HttpClientName = "aihub-preview-gateway";
    private const string CookieName = "aihub_preview";
    private const string EnterPath = "/__aihub/enter";
    private static readonly TimeSpan SessionTtl = TimeSpan.FromHours(8);

    private static readonly HashSet<string> Hop = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection", "keep-alive", "proxy-authenticate", "proxy-authorization", "te", "trailer", "transfer-encoding", "upgrade", "host", "content-length",
    };

    /// <summary>Handles every request below the preview domain (nothing there falls through to the hub); other hosts continue down the pipeline.</summary>
    public static IApplicationBuilder Use(IApplicationBuilder app) => app.UseWhen(
        context => context.Request.Path.Equals(AskPath, StringComparison.Ordinal) ||
            PreviewHosts.IsPreviewHost(context.Request.Host.Host, context.RequestServices.GetRequiredService<IOptions<PreviewOptions>>().Value.Domain),
        branch =>
        {
            branch.UseWebSockets();
            branch.Run(context => context.Request.Path.Equals(AskPath, StringComparison.Ordinal) ? AskAsync(context) : HandleAsync(context));
        });

    /// <summary>Internal-network only (the public proxy does not route it): the edge proxy asks before it requests a certificate for a preview host.</summary>
    internal const string AskPath = "/__aihub/preview-tls";

    internal static async Task AskAsync(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<IOptions<PreviewOptions>>().Value;
        var parsed = PreviewHosts.Parse(context.Request.Query["domain"].ToString(), options.Domain);
        var db = context.RequestServices.GetRequiredService<ProjectsDbContext>();
        var project = parsed is { } host
            ? await db.Projects.AsNoTracking().FirstOrDefaultAsync(x => x.Id == host.ProjectId && x.ArchivedAt == null && x.VpsId != null, context.RequestAborted) : null;
        var known = project is not null;
        if (known && parsed!.Value.Port is { } port)
            known = options.TunnelFor(project!.VpsId) is { PortsProxy.Length: > 0 } &&
                await context.RequestServices.GetRequiredService<Containers.PreviewPorts>().FindAsync(project, port, fresh: false, context.RequestAborted) is not null;
        context.Response.StatusCode = known ? 200 : 404;
    }

    internal static async Task HandleAsync(HttpContext context)
    {
        var options = context.RequestServices.GetRequiredService<IOptions<PreviewOptions>>().Value;
        var tokens = context.RequestServices.GetRequiredService<PreviewTokens>();
        var request = context.Request;
        context.Response.Headers.CacheControl = "private, no-store";
        if (PreviewHosts.Parse(request.Host.Host, options.Domain) is not { } host)
        {
            await PageAsync(context, 404, "No preview", "There is no preview at this address.", options);
            return;
        }

        var (projectId, hostPort) = host;
        var scope = PreviewHosts.Scope(projectId, hostPort);
        if (request.Path.Equals(EnterPath, StringComparison.Ordinal))
        {
            if (!tokens.Verify(request.Query["t"], PreviewTokens.Enter, scope))
            {
                await PageAsync(context, 401, "Sign-in expired", "Reload the preview from the hub workspace.", options);
                return;
            }
            context.Response.Cookies.Append(CookieName, tokens.Issue(PreviewTokens.Session, scope, SessionTtl), new CookieOptions
            {
                HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/", MaxAge = SessionTtl,
            });
            var next = request.Query["r"].ToString();
            context.Response.Redirect(next.StartsWith('/') && !next.StartsWith("//", StringComparison.Ordinal) && !next.Contains('\\') ? next : "/");
            return;
        }

        if (!tokens.Verify(request.Cookies[CookieName], PreviewTokens.Session, scope))
        {
            await UnauthenticatedAsync(context, host, options);
            return;
        }

        var db = context.RequestServices.GetRequiredService<ProjectsDbContext>();
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId && x.ArchivedAt == null, context.RequestAborted);
        var tunnel = project is null ? null : options.TunnelFor(project.VpsId);
        if (project is null || tunnel is null || (hostPort is null ? string.IsNullOrEmpty(tunnel.Upstream) : string.IsNullOrEmpty(tunnel.PortsProxy)))
        {
            await PageAsync(context, 404, "No preview", hostPort is null ? "This project has no preview on a server." : "This project has no ports on a server.", options);
            return;
        }
        if (hostPort is null)
        {
            if (!PreviewUrls.IsLive(project))
            {
                await PageAsync(context, 503, "The project is not running", "Start it in the hub workspace, then reload.", options);
                return;
            }
            await ForwardAsync(context, tunnel, options);
            return;
        }

        var published = await context.RequestServices.GetRequiredService<Containers.PreviewPorts>().FindAsync(project, hostPort.Value, fresh: false, context.RequestAborted);
        if (published is null)
        {
            await PageAsync(context, 404, "No such port", "No running container of this project publishes this port.", options);
            return;
        }
        await ForwardAsync(context, tunnel, options, new PortRoute(tunnel.PortsProxy, published.Address, published.Port));
    }

    /// <summary>
    /// No (valid) session: a browser navigation is sent to the hub, which signs the user in (or confirms the session), checks the project
    /// access and returns here with a one-shot token; everything else (XHR, fetch, assets, curl) gets 401.
    /// </summary>
    private static async Task UnauthenticatedAsync(HttpContext context, (string ProjectId, int? Port) host, PreviewOptions options)
    {
        var request = context.Request;
        var navigation = HttpMethods.IsGet(request.Method) && !context.WebSockets.IsWebSocketRequest &&
            (request.Headers["Sec-Fetch-Dest"].ToString() is "document" ||
             request.Headers["Sec-Fetch-Dest"].Count == 0 && request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase));
        if (navigation)
        {
            var back = request.Path + request.QueryString;
            context.Response.Redirect($"{options.HubOrigin.TrimEnd('/')}/preview/open?host={Uri.EscapeDataString(request.Host.Host)}&r={Uri.EscapeDataString(back.Length > 2000 ? "/" : back)}");
            return;
        }
        if (request.Headers.Accept.ToString().Contains("text/html", StringComparison.OrdinalIgnoreCase))
        {
            await PageAsync(context, 401, "Sign in to the hub to see this preview", "Open the project in the hub workspace; the preview opens there after you sign in.", options);
            return;
        }
        context.Response.StatusCode = 401;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync("{\"error\":\"hub_login_required\"}", context.RequestAborted);
    }

    /// <summary>A container port reached through the tunnel's SOCKS proxy: the connection is made from the VPS to <c>Address:Port</c> there.</summary>
    internal sealed record PortRoute(string Proxy, string Address, int Port)
    {
        public string Base => Address.Contains(':', StringComparison.Ordinal) ? $"http://[{Address}]:{Port}" : $"http://{Address}:{Port}";
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, HttpMessageInvoker> PortClients = new(StringComparer.Ordinal);

    /// <summary>Test seam: replaces the SOCKS-based client of a port route.</summary>
    internal static Func<string, HttpMessageInvoker>? PortClientOverride { get; set; }

    private static HttpMessageInvoker PortClient(string proxy) => PortClientOverride?.Invoke(proxy) ?? PortClients.GetOrAdd(proxy, address => new HttpMessageInvoker(new SocketsHttpHandler
    {
        Proxy = new WebProxy(new Uri(address)), UseProxy = true, AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
        ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    }));

    internal static async Task ForwardAsync(HttpContext context, PreviewTunnel tunnel, PreviewOptions options, PortRoute? port = null)
    {
        var request = context.Request;
        if (context.WebSockets.IsWebSocketRequest)
        {
            await ForwardWebSocketAsync(context, tunnel, port);
            return;
        }

        HttpMessageInvoker client = port is null ? context.RequestServices.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName) : PortClient(port.Proxy);
        using var message = new HttpRequestMessage(new HttpMethod(request.Method), (port?.Base ?? tunnel.Upstream.TrimEnd('/')) + request.Path + request.QueryString);
        foreach (var header in request.Headers)
        {
            if (Hop.Contains(header.Key) || header.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase)) continue;
            message.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }
        var cookies = request.Cookies.Where(x => x.Key != CookieName).Select(x => $"{x.Key}={x.Value}").ToArray();
        if (cookies.Length > 0) message.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies));
        // The project must see the address the browser used (an app that calls itself back builds URLs from Host), not the tunnel's.
        message.Headers.Host = request.Host.Value;
        message.Headers.TryAddWithoutValidation("X-Forwarded-Host", request.Host.Value);
        message.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        if (context.Connection.RemoteIpAddress is { } remote_ip) message.Headers.TryAddWithoutValidation("X-Forwarded-For", remote_ip.ToString());
        if (request.ContentLength is > 0 || request.Headers.ContainsKey("Transfer-Encoding"))
        {
            message.Content = new StreamContent(request.Body);
            foreach (var header in request.Headers.Where(x => x.Key.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) && x.Key != "Content-Length"))
                message.Content.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
        }

        HttpResponseMessage response;
        try
        {
            response = client is HttpClient http
                ? await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted)
                : await client.SendAsync(message, context.RequestAborted);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            await PageAsync(context, 502, "The server did not answer",
                "The tunnel to the project's server is down or the web service is not listening. Check the project's runtime, then reload.", options);
            return;
        }

        using (response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (Hop.Contains(header.Key) || header.Key.Equals("X-Frame-Options", StringComparison.OrdinalIgnoreCase)) continue;
                var values = header.Value.ToArray();
                if (header.Key.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase))
                    values = values.Select(DropFrameAncestors).Where(x => x.Length > 0).ToArray();
                if (values.Length > 0) context.Response.Headers.Append(header.Key, values);
            }
            context.Response.Headers.ContentSecurityPolicy = Append(context.Response.Headers.ContentSecurityPolicy.ToString(), $"frame-ancestors {options.HubOrigin}");
            await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);
            await body.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }

    private static readonly HashSet<string> WebSocketOwn = new(StringComparer.OrdinalIgnoreCase)
    {
        "connection", "upgrade", "host", "cookie", "sec-websocket-key", "sec-websocket-version", "sec-websocket-extensions", "sec-websocket-protocol", "sec-websocket-accept",
        "content-length", "transfer-encoding", "origin",
    };

    /// <summary>Relays a WebSocket (hot reload, live apps) to the tunnel; the browser's Host and origin travel unchanged.</summary>
    internal static async Task ForwardWebSocketAsync(HttpContext context, PreviewTunnel tunnel, PortRoute? port = null)
    {
        var request = context.Request;
        var upstream = new Uri((port?.Base ?? tunnel.Upstream.TrimEnd('/')) + request.Path + request.QueryString);
        using var outbound = new System.Net.WebSockets.ClientWebSocket();
        if (port is not null) outbound.Options.Proxy = new WebProxy(new Uri(port.Proxy));
        foreach (var protocol in context.WebSockets.WebSocketRequestedProtocols) outbound.Options.AddSubProtocol(protocol);
        foreach (var header in request.Headers.Where(x => !WebSocketOwn.Contains(x.Key) && !x.Key.StartsWith("Sec-WebSocket", StringComparison.OrdinalIgnoreCase)))
            try { outbound.Options.SetRequestHeader(header.Key, header.Value.ToString()); } catch (ArgumentException) { /* a header the stack owns */ }
        var cookies = string.Join("; ", request.Cookies.Where(x => x.Key != CookieName).Select(x => $"{x.Key}={x.Value}"));
        if (cookies.Length > 0) outbound.Options.SetRequestHeader("Cookie", cookies);
        outbound.Options.SetRequestHeader("Host", request.Host.Value);
        outbound.Options.SetRequestHeader("X-Forwarded-Host", request.Host.Value);
        outbound.Options.SetRequestHeader("X-Forwarded-Proto", "https");
        if (request.Headers.Origin.Count > 0) outbound.Options.SetRequestHeader("Origin", request.Headers.Origin.ToString());

        var ub = new UriBuilder(upstream) { Scheme = upstream.Scheme == Uri.UriSchemeHttps ? "wss" : "ws" };
        try
        {
            await outbound.ConnectAsync(ub.Uri, context.RequestAborted);
        }
        catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or HttpRequestException or TaskCanceledException && !context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = 502;
            return;
        }

        using var inbound = await context.WebSockets.AcceptWebSocketAsync(outbound.SubProtocol);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        await Task.WhenAny(Pump(inbound, outbound, stop.Token), Pump(outbound, inbound, stop.Token));
        await stop.CancelAsync();
    }

    private static async Task Pump(System.Net.WebSockets.WebSocket from, System.Net.WebSockets.WebSocket to, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var result = await from.ReceiveAsync(buffer, ct);
                if (result.MessageType == System.Net.WebSockets.WebSocketMessageType.Close)
                {
                    if (to.State is System.Net.WebSockets.WebSocketState.Open or System.Net.WebSockets.WebSocketState.CloseReceived)
                        await to.CloseOutputAsync(result.CloseStatus ?? System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, result.CloseStatusDescription, ct);
                    return;
                }
                await to.SendAsync(buffer.AsMemory(0, result.Count), result.MessageType, result.EndOfMessage, ct);
            }
        }
        catch (Exception exception) when (exception is System.Net.WebSockets.WebSocketException or OperationCanceledException or ObjectDisposedException)
        {
            // One side went away; the other is closed by the caller.
        }
    }

    private static string Append(string existing, string directive) => existing.Length == 0 ? directive : existing + ", " + directive;

    internal static string DropFrameAncestors(string policy) => string.Join(';',
        policy.Split(';').Where(part => !part.TrimStart().StartsWith("frame-ancestors", StringComparison.OrdinalIgnoreCase))).Trim();

    /// <summary>Asks the tunnel's far end for <c>/</c>: whether the web entry answers, for the workspace to explain instead of showing a blank frame.</summary>
    internal static async Task<(bool Reachable, int? Status)> ProbeAsync(HttpClient client, PreviewTunnel tunnel, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(6));
        try
        {
            using var response = await client.GetAsync(tunnel.Upstream.TrimEnd('/') + "/", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return (response.StatusCode < HttpStatusCode.InternalServerError, (int)response.StatusCode);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return (false, null);
        }
    }

    private static async Task PageAsync(HttpContext context, int status, string title, string text, PreviewOptions options)
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.ContentSecurityPolicy = $"default-src 'none'; style-src 'unsafe-inline'; frame-ancestors {options.HubOrigin}";
        var html = $"<!doctype html><meta charset=utf-8><meta name=viewport content=\"width=device-width,initial-scale=1\"><title>{WebUtility.HtmlEncode(title)}</title>" +
            "<body style=\"font:16px system-ui,sans-serif;display:grid;place-items:center;min-height:100vh;margin:0;color:#444\">" +
            $"<main style=\"max-width:32rem;padding:2rem\"><h1 style=\"font-size:1.2rem\">{WebUtility.HtmlEncode(title)}</h1><p>{WebUtility.HtmlEncode(text)}</p></main></body>";
        await context.Response.WriteAsync(html, context.RequestAborted);
    }
}
