using System.Net;
using System.Net.WebSockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Runtime;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Tests;

public sealed class PreviewGatewayTests
{
    private const string Vps = "vps_01ABC";
    private const string Domain = "preview.iso.com.az";
    private static readonly PreviewOptions Options = new()
    {
        Mode = "disabled", Domain = Domain, SigningKey = "test-key",
        Tunnels = new() { [Vps.ToUpperInvariant()] = new PreviewTunnel { Upstream = "http://relay:18082", Port = 8080, PortsProxy = "socks5://relay:18083" } },
    };

    private static ProjectRow Project(string? vps = Vps, string state = RuntimeStates.Running, string? address = null) => new()
    {
        Id = "prj_01M8P7BGNGJDNHFJQYD58E4QCK", TenantId = "ten_1", Name = "core_v3", Engine = "git", RunnerId = "rnr_1", VpsId = vps,
        SourceKind = "git", Status = "ready", ProfileStatus = "done", Port = 4200, RuntimeState = state, PreviewAddress = address,
    };

    [Fact]
    public void Host_label_round_trips_the_project_id_and_rejects_foreign_hosts()
    {
        var project = Project();
        var url = PreviewHosts.Url(project.Id, Domain);

        Assert.Equal("https://prj-01m8p7bgngjdnhfjqyd58e4qck.preview.iso.com.az/", url);
        Assert.Equal(project.Id, PreviewHosts.ProjectId(new Uri(url).Host, Domain));
        Assert.Null(PreviewHosts.ProjectId("hub.iso.com.az", Domain));
        Assert.Null(PreviewHosts.ProjectId("evil.preview.iso.com.az", Domain));
        Assert.Null(PreviewHosts.ProjectId("prj-01m8.x.preview.iso.com.az", Domain));
    }

    [Fact]
    public void Vps_project_gets_a_gateway_url_only_while_it_runs_and_reports_the_real_port()
    {
        var urls = PreviewUrls.Create(Options);

        Assert.Equal(PreviewHosts.Url(Project().Id, Domain), urls.UrlFor(Project()));
        Assert.Null(urls.UrlFor(Project(state: RuntimeStates.Stopped)));
        Assert.Equal(8080, urls.PortFor(Project()));
        Assert.Equal(4200, urls.PortFor(Project(vps: "vps_other")));
        Assert.Null(urls.UrlFor(Project(vps: "vps_other")));
        Assert.Equal("https://custom.example.com/", urls.UrlFor(Project(address: "https://custom.example.com/")));
    }

    [Fact]
    public void Tokens_are_bound_to_purpose_project_and_time()
    {
        var clock = new Clock();
        var tokens = new PreviewTokens(Microsoft.Extensions.Options.Options.Create(Options), new ConfigurationBuilder().Build(), clock);
        var token = tokens.Issue(PreviewTokens.Enter, "prj_1", TimeSpan.FromMinutes(2));

        Assert.True(tokens.Verify(token, PreviewTokens.Enter, "prj_1"));
        Assert.False(tokens.Verify(token, PreviewTokens.Session, "prj_1"));
        Assert.False(tokens.Verify(token, PreviewTokens.Enter, "prj_2"));
        Assert.False(tokens.Verify(token[..^2] + "AA", PreviewTokens.Enter, "prj_1"));
        Assert.False(tokens.Verify("garbage", PreviewTokens.Enter, "prj_1"));
        Assert.False(tokens.Verify(null, PreviewTokens.Enter, "prj_1"));
        clock.Advance(TimeSpan.FromMinutes(3));
        Assert.False(tokens.Verify(token, PreviewTokens.Enter, "prj_1"));
    }

    private static (DefaultHttpContext Context, PreviewTokens Tokens) Context(string host, string path, Func<HttpRequestMessage, HttpResponseMessage>? upstream = null)
    {
        var options = Microsoft.Extensions.Options.Options.Create(Options);
        var tokens = new PreviewTokens(options, new ConfigurationBuilder().Build(), TimeProvider.System);
        var services = new ServiceCollection().AddSingleton(options).AddSingleton(tokens)
            .AddSingleton<IHttpClientFactory>(new Factory(upstream ?? (_ => new HttpResponseMessage(HttpStatusCode.OK)))).BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Host = new HostString(host);
        context.Request.Path = path;
        context.Request.Method = "GET";
        context.Response.Body = new MemoryStream();
        return (context, tokens);
    }

    private static string Body(HttpContext context)
    {
        context.Response.Body.Position = 0;
        return new StreamReader(context.Response.Body).ReadToEnd();
    }

    private static readonly string Host = PreviewHosts.Label("prj_01M8P7BGNGJDNHFJQYD58E4QCK") + "." + Domain;

    private static DefaultHttpContext Unauthenticated(string host, string path, string accept = "*/*", string? fetchDest = null, string method = "GET")
    {
        var (context, _) = Context(host, path);
        context.Request.Method = method;
        context.Request.Headers.Accept = accept;
        if (fetchDest is not null) context.Request.Headers["Sec-Fetch-Dest"] = fetchDest;
        return context;
    }

    [Fact]
    public async Task Without_a_session_a_browser_navigation_is_sent_to_the_hub_and_everything_else_gets_401()
    {
        var navigation = Unauthenticated(Host, "/reports", "text/html,application/xhtml+xml", "document");
        navigation.Request.QueryString = new QueryString("?a=1");
        await PreviewGateway.HandleAsync(navigation);
        Assert.Equal(302, navigation.Response.StatusCode);
        var location = navigation.Response.Headers.Location.ToString();
        Assert.StartsWith("https://hub.iso.com.az/preview/open?host=" + Uri.EscapeDataString(Host), location, StringComparison.Ordinal);
        Assert.Contains("&r=" + Uri.EscapeDataString("/reports?a=1"), location, StringComparison.Ordinal);

        var xhr = Unauthenticated(Host, "/api/items", "application/json", "empty");
        await PreviewGateway.HandleAsync(xhr);
        Assert.Equal(401, xhr.Response.StatusCode);
        Assert.Contains("hub_login_required", Body(xhr), StringComparison.Ordinal);

        var curl = Unauthenticated(Host, "/");
        await PreviewGateway.HandleAsync(curl);
        Assert.Equal(401, curl.Response.StatusCode);
        Assert.False(curl.Response.Headers.ContainsKey("Location"));

        var frame = Unauthenticated(Host, "/", "text/html", "iframe");
        await PreviewGateway.HandleAsync(frame);
        Assert.Equal(401, frame.Response.StatusCode);
        Assert.Contains("Sign in to the hub", Body(frame), StringComparison.Ordinal);
        Assert.Contains("frame-ancestors https://hub.iso.com.az", frame.Response.Headers.ContentSecurityPolicy.ToString(), StringComparison.Ordinal);

        var post = Unauthenticated(Host, "/", "text/html", "document", "POST");
        await PreviewGateway.HandleAsync(post);
        Assert.Equal(401, post.Response.StatusCode);
    }

    private static readonly string PortHost = PreviewHosts.Label("prj_01M8P7BGNGJDNHFJQYD58E4QCK", 8081) + "." + Domain;

    [Fact]
    public void A_container_port_has_its_own_host_label_and_session_scope()
    {
        Assert.Equal("prj-01m8p7bgngjdnhfjqyd58e4qck--8081.preview.iso.com.az", PortHost);
        Assert.Equal(("prj_01M8P7BGNGJDNHFJQYD58E4QCK", (int?)8081), PreviewHosts.Parse(PortHost, Domain));
        Assert.Null(PreviewHosts.ProjectId(PortHost, Domain));
        Assert.Equal(("prj_01M8P7BGNGJDNHFJQYD58E4QCK", (int?)null), PreviewHosts.Parse(Host, Domain));
        Assert.Null(PreviewHosts.Parse("prj--8081.preview.iso.com.az", Domain));
        Assert.Null(PreviewHosts.Parse("prj-01m8--db.preview.iso.com.az", Domain));
        Assert.Null(PreviewHosts.Parse("prj-01m8--0.preview.iso.com.az", Domain));
        Assert.Null(PreviewHosts.Parse("prj-01m8--65536.preview.iso.com.az", Domain));
        Assert.Null(PreviewHosts.Parse("prj-01m8--08081.preview.iso.com.az", Domain));
        Assert.NotEqual(PreviewHosts.Scope("prj_1", null), PreviewHosts.Scope("prj_1", 8081));
        Assert.NotEqual(PreviewHosts.Scope("prj_1", 8081), PreviewHosts.Scope("prj_1", 8082));
    }

    [Fact]
    public async Task An_app_session_never_opens_a_container_port_and_a_port_session_never_opens_the_app_or_another_port()
    {
        var (app, tokens) = Context(Host, "/");
        var appCookie = "aihub_preview=" + tokens.Issue(PreviewTokens.Session, PreviewHosts.Scope("prj_01M8P7BGNGJDNHFJQYD58E4QCK", null), TimeSpan.FromHours(1));
        var portCookie = "aihub_preview=" + tokens.Issue(PreviewTokens.Session, PreviewHosts.Scope("prj_01M8P7BGNGJDNHFJQYD58E4QCK", 8081), TimeSpan.FromHours(1));
        _ = app;
        foreach (var (host, cookie) in new[] { (PortHost, appCookie), (Host, portCookie), (PreviewHosts.Label("prj_01M8P7BGNGJDNHFJQYD58E4QCK", 8082) + "." + Domain, portCookie) })
        {
            var (context, _) = Context(host, "/", _ => throw new InvalidOperationException("must not reach the upstream"));
            context.Request.Headers.Cookie = cookie;
            context.Request.Headers.Accept = "application/json";
            await PreviewGateway.HandleAsync(context);
            Assert.Equal(401, context.Response.StatusCode);
        }
    }

    [Fact]
    public async Task Every_host_below_the_preview_domain_is_the_gateways_and_unknown_labels_get_404()
    {
        var (context, _) = Context("evil." + Domain, "/api/v1/projects");
        await PreviewGateway.HandleAsync(context);
        Assert.Equal(404, context.Response.StatusCode);
        Assert.True(PreviewHosts.IsPreviewHost("evil." + Domain, Domain));
        Assert.False(PreviewHosts.IsPreviewHost("hub.iso.com.az", Domain));
        Assert.False(PreviewHosts.IsPreviewHost(Domain, Domain));
    }

    [Fact]
    public async Task Entry_token_buys_a_secure_session_cookie_and_only_redirects_locally()
    {
        var (context, tokens) = Context(Host, "/__aihub/enter");
        context.Request.QueryString = new QueryString("?r=//evil.example&t=" + Uri.EscapeDataString(tokens.Issue(PreviewTokens.Enter, "prj_01M8P7BGNGJDNHFJQYD58E4QCK", TimeSpan.FromMinutes(1))));
        await PreviewGateway.HandleAsync(context);

        Assert.Equal(302, context.Response.StatusCode);
        Assert.Equal("/", context.Response.Headers.Location.ToString());
        var cookie = context.Response.Headers.SetCookie.ToString();
        Assert.Contains("aihub_preview=", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);

        var (rejected, _) = Context(Host, "/__aihub/enter");
        rejected.Request.QueryString = new QueryString("?t=bad");
        await PreviewGateway.HandleAsync(rejected);
        Assert.Equal(401, rejected.Response.StatusCode);
    }

    [Fact]
    public async Task Forwarding_strips_frame_blocking_headers_and_lets_only_the_hub_embed()
    {
        HttpRequestMessage? seen = null;
        var (context, _) = Context(Host, "/index.html", request =>
        {
            seen = request;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<title>Tabus</title>") };
            response.Headers.TryAddWithoutValidation("X-Frame-Options", "DENY");
            response.Headers.TryAddWithoutValidation("Content-Security-Policy", "default-src 'self'; frame-ancestors 'none'");
            return response;
        });
        context.Request.Headers.Cookie = "aihub_preview=secret; theme=dark";
        await PreviewGateway.ForwardAsync(context, Options.Tunnels[Vps.ToUpperInvariant()], Options);

        Assert.Equal("http://relay:18082/index.html", seen!.RequestUri!.ToString());
        Assert.Equal(Host, seen.Headers.Host);
        Assert.Equal([Host], seen.Headers.GetValues("X-Forwarded-Host"));
        Assert.Equal(["https"], seen.Headers.GetValues("X-Forwarded-Proto"));
        Assert.Equal(["theme=dark"], seen.Headers.GetValues("Cookie"));
        Assert.False(context.Response.Headers.ContainsKey("X-Frame-Options"));
        var csp = context.Response.Headers.ContentSecurityPolicy.ToString();
        Assert.DoesNotContain("'none'", csp, StringComparison.Ordinal);
        Assert.Contains("frame-ancestors https://hub.iso.com.az", csp, StringComparison.Ordinal);
        Assert.Equal("<title>Tabus</title>", Body(context));
    }

    [Fact]
    public async Task A_dead_tunnel_answers_with_an_explanation_not_a_blank_page()
    {
        var (context, _) = Context(Host, "/", _ => throw new HttpRequestException("refused"));
        await PreviewGateway.ForwardAsync(context, Options.Tunnels[Vps.ToUpperInvariant()], Options);

        Assert.Equal(502, context.Response.StatusCode);
        Assert.Contains("did not answer", Body(context), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_tells_a_down_tunnel_from_a_failing_web_service()
    {
        var tunnel = Options.Tunnels[Vps.ToUpperInvariant()];
        Assert.Equal((true, 200), await PreviewGateway.ProbeAsync(new HttpClient(new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK))), tunnel, default));
        Assert.Equal((false, 502), await PreviewGateway.ProbeAsync(new HttpClient(new Fake(_ => new HttpResponseMessage(HttpStatusCode.BadGateway))), tunnel, default));
        Assert.Equal((false, null), await PreviewGateway.ProbeAsync(new HttpClient(new Fake(_ => throw new HttpRequestException("refused"))), tunnel, default));
    }

    [Fact]
    public async Task A_websocket_is_relayed_in_both_directions_with_the_original_host()
    {
        string? upstreamHost = null, upstreamCookie = null;
        var upstream = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        upstream.WebHost.UseUrls("http://127.0.0.1:0");
        upstream.Logging.ClearProviders();
        await using var upstreamApp = upstream.Build();
        upstreamApp.UseWebSockets();
        upstreamApp.Run(async context =>
        {
            upstreamHost = context.Request.Host.Value;
            upstreamCookie = context.Request.Headers.Cookie.ToString();
            using var socket = await context.WebSockets.AcceptWebSocketAsync("chat");
            var buffer = new byte[1024];
            var received = await socket.ReceiveAsync(buffer, default);
            await socket.SendAsync(Encoding.UTF8.GetBytes("echo:" + Encoding.UTF8.GetString(buffer, 0, received.Count)), WebSocketMessageType.Text, true, default);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", default);
        });
        await upstreamApp.StartAsync();
        var upstreamUrl = upstreamApp.Urls.First();

        var gateway = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        gateway.WebHost.UseUrls("http://127.0.0.1:0");
        gateway.Logging.ClearProviders();
        await using var gatewayApp = gateway.Build();
        gatewayApp.UseWebSockets();
        gatewayApp.Run(context => PreviewGateway.ForwardWebSocketAsync(context, new PreviewTunnel { Upstream = upstreamUrl }));
        await gatewayApp.StartAsync();

        using var client = new ClientWebSocket();
        client.Options.AddSubProtocol("chat");
        client.Options.SetRequestHeader("Cookie", "aihub_preview=secret; theme=dark");
        client.Options.SetRequestHeader("Host", Host);
        await client.ConnectAsync(new Uri(gatewayApp.Urls.First().Replace("http", "ws", StringComparison.Ordinal)), default);
        await client.SendAsync(Encoding.UTF8.GetBytes("hello"), WebSocketMessageType.Text, true, default);
        var buffer = new byte[1024];
        var reply = await client.ReceiveAsync(buffer, default);

        Assert.Equal("echo:hello", Encoding.UTF8.GetString(buffer, 0, reply.Count));
        Assert.Equal("chat", client.SubProtocol);
        Assert.Equal(Host, upstreamHost);
        Assert.Equal("theme=dark", upstreamCookie);
    }

    [Fact]
    public async Task A_container_port_is_reached_through_the_socks_proxy_with_the_original_host()
    {
        var route = new PreviewGateway.PortRoute("socks5://relay:18083", "127.0.0.1", 8081);
        string? proxy = null;
        HttpRequestMessage? seen = null;
        PreviewGateway.PortClientOverride = address =>
        {
            proxy = address;
            return new HttpMessageInvoker(new Fake(request => { seen = request; return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("phpMyAdmin") }; }));
        };
        try
        {
            var (context, _) = Context(PortHost, "/index.php");
            context.Request.QueryString = new QueryString("?route=/");
            context.Request.Headers.Cookie = "aihub_preview=secret; pma=1";
            await PreviewGateway.ForwardAsync(context, Options.Tunnels[Vps.ToUpperInvariant()], Options, route);

            Assert.Equal("socks5://relay:18083", proxy);
            Assert.Equal("http://127.0.0.1:8081/index.php?route=/", seen!.RequestUri!.ToString());
            Assert.Equal(PortHost, seen.Headers.Host);
            Assert.Equal(["pma=1"], seen.Headers.GetValues("Cookie"));
            Assert.Equal("phpMyAdmin", Body(context));
            Assert.Equal("http://[::1]:9000", new PreviewGateway.PortRoute("x", "::1", 9000).Base);
        }
        finally
        {
            PreviewGateway.PortClientOverride = null;
        }
    }

    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan span) => now += span;
    }

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }

    private sealed class Factory(Func<HttpRequestMessage, HttpResponseMessage> respond) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Fake(respond));
    }
}
