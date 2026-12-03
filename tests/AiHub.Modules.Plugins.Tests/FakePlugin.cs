using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Plugins.Tests;

internal sealed record Recorded(string Path, string Tenant, IReadOnlyDictionary<string, string> Headers, byte[] Body)
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement.Clone();
}

/// <summary>A plugin that runs outside the platform: a real HTTP server that serves a manifest and answers hooks, actions and deploys.</summary>
internal sealed class FakePlugin : IAsyncDisposable
{
    public const string PluginId = "com.example.checker";
    private readonly WebApplication app;
    private int flakyCalls;

    public FakePlugin()
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        app = builder.Build();
        app.MapGet("/manifest.json", () => Results.Text(ManifestJson(), "application/json"));
        app.MapGet("/broken-manifest.json", () => Results.Text("""{"manifest":1,"id":"nope","name":"","version":"x","hooks":[{"event":"made.up","url":"/x"}]}""", "application/json"));
        app.MapPost("/{**path}", async (HttpContext http, string path) => await HandleAsync(http, "/" + path));
        app.Start();
        BaseUrl = app.Urls.First();
    }

    public string BaseUrl { get; }
    public ConcurrentQueue<Recorded> Calls { get; } = new();

    public string ManifestUrl => BaseUrl + "/manifest.json";

    public string ManifestJson() => Template.Replace("__ID__", PluginId, StringComparison.Ordinal).Replace("__BASE__", BaseUrl, StringComparison.Ordinal);

    private const string Template = """
        {
          "manifest": 1, "id": "__ID__", "name": "Checker", "version": "1.2.0", "publisher": {"name": "Example", "key_id": "k1"},
          "endpoint": {"base_url": "__BASE__", "headers": {"X-Plugin-Token": "{secrets.endpoint_token}"}},
          "workspace": { "tracked_paths": ["site/extensions/"] },
          "hooks": [
            {"event": "agent.file.before_write", "url": "/hooks/file-before", "timeout_ms": 400, "failure_mode": "fail_closed", "match": {"paths": ["src/**"]}},
            {"event": "agent.file.after_write", "url": "/hooks/file-after", "timeout_ms": 400},
            {"event": "pr.opened", "url": "/hooks/notify"},
            {"event": "task.started", "url": "/hooks/notify"},
            {"event": "deploy.before", "url": "/hooks/boom", "timeout_ms": 400, "failure_mode": "fail_open"},
            {"event": "project.added", "url": "/hooks/flaky", "retries": 2, "timeout_ms": 1000}
          ],
          "agent_tool_servers": [{"key": "lint", "mcp": {"url": "__BASE__/mcp", "tools": ["lint.run"], "headers": {"Authorization": "Bearer {secrets.endpoint_token}"}}}],
          "actions": [
            {"key": "restart", "label": "Restart checker", "scope": "project", "url": "/actions/restart"},
            {"key": "wipe", "label": "Wipe cache", "scope": "project", "url": "/actions/wipe", "sensitive": true, "grant_ttl_seconds": 3600},
            {"key": "wipe_always", "label": "Wipe now", "scope": "task", "url": "/actions/wipe", "sensitive": true},
            {"key": "wipe_short", "label": "Wipe short", "scope": "project", "url": "/actions/wipe", "sensitive": true, "grant_ttl_seconds": 1}
          ],
          "deploy_targets": [{"type": "custom", "label": "Custom cloud", "url": "/deploy/custom"}],
          "agent_instructions": [{"key": "style", "text": "Follow the checker rules."}],
          "settings": {"schema": {"type": "object", "required": ["endpoint_token"], "properties": {
            "endpoint_token": {"type": "string", "secret": true, "minLength": 3},
            "level": {"type": "string", "enum": ["low", "mid", "high"], "default": "low", "x-project": "tighten", "x-stricter": "later"},
            "strict": {"type": "boolean", "x-project": "tighten"},
            "max_files": {"type": "integer", "minimum": 1, "maximum": 100, "x-project": "tighten"},
            "note": {"type": "string", "x-project": "any"},
            "region": {"type": "string"}
          }}}
        }
        """;

    private async Task<IResult> HandleAsync(HttpContext http, string path)
    {
        using var memory = new MemoryStream();
        await http.Request.Body.CopyToAsync(memory);
        var body = memory.ToArray();
        var headers = http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        Calls.Enqueue(new Recorded(path, headers.GetValueOrDefault("X-AiHub-Tenant", string.Empty), headers, body));
        var data = JsonDocument.Parse(body).RootElement;
        var filePath = data.TryGetProperty("data", out var inner) && inner.TryGetProperty("path", out var p) ? p.GetString() ?? string.Empty : string.Empty;
        switch (path)
        {
            case "/hooks/file-before":
                if (filePath.Contains("slow", StringComparison.Ordinal))
                {
                    await Task.Delay(1500);
                }

                return filePath.Contains("forbidden", StringComparison.Ordinal)
                    ? Results.Json(new { decision = "deny", reason = "Writing here is not allowed." })
                    : Results.Json(new { decision = "allow" });
            case "/hooks/file-after":
                return filePath.Contains("revert-me", StringComparison.Ordinal)
                    ? Results.Json(new { decision = "revert", reason = "Lint failed." })
                    : filePath.Contains("hang", StringComparison.Ordinal) ? await Hang() : Results.Json(new { decision = "allow" });
            case "/hooks/boom":
                return Results.StatusCode(500);
            case "/hooks/flaky":
                return Interlocked.Increment(ref flakyCalls) <= 2 ? Results.StatusCode(503) : Results.Ok(new { ok = true });
            case "/actions/restart":
                return Results.Json(new { restarted = true });
            case "/actions/wipe":
                return Results.Json(new { wiped = true });
            case "/deploy/custom":
                return Results.Json(new { succeeded = true, url = "https://custom.example/app", log = new[] { "uploaded", "switched" } });
            default:
                return Results.Ok(new { ok = true });
        }
    }

    private static async Task<IResult> Hang()
    {
        await Task.Delay(1500);
        return Results.Json(new { decision = "allow" });
    }

    public int FlakyCalls => Volatile.Read(ref flakyCalls);

    public IEnumerable<Recorded> For(string tenant, string path) => Calls.Where(c => c.Tenant == tenant && c.Path == path);

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync();
        await app.DisposeAsync();
    }
}
