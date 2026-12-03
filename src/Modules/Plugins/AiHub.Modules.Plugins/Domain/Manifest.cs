using System.Text.Json;
using System.Text.RegularExpressions;
using AiHub.Modules.Plugins.Contracts;

namespace AiHub.Modules.Plugins.Domain;

internal sealed record HookDef(string Event, string Url, int TimeoutMs, bool FailClosed, int Retries, IReadOnlyList<string> Paths);

internal sealed record McpDef(string Key, string Url, IReadOnlyList<string> Tools, IReadOnlyDictionary<string, string> Headers, bool RunContext);

internal sealed record ActionDef(string Key, string Label, string? Icon, string Scope, string Url, bool Sensitive, int GrantTtlSeconds, int TimeoutMs, JsonElement? InputSchema, bool TaskChanges = false, bool Delegable = false);

internal sealed record ResourceTypeDef(string Key, string Label, string ProcessUrl, string? ReadUrl);
internal sealed record DeployTargetDef(string Type, string Label, string Url, int TimeoutMs);

internal sealed record InstructionDef(string Key, string Text);

internal sealed record PluginManifest(
    string Id, string Name, string Version, string Publisher, string? BaseUrl, IReadOnlyDictionary<string, string> Headers,
    IReadOnlyList<HookDef> Hooks, IReadOnlyList<McpDef> McpServers, IReadOnlyList<ActionDef> Actions,
    IReadOnlyList<DeployTargetDef> DeployTargets, IReadOnlyList<InstructionDef> Instructions, JsonElement? SettingsSchema,
    IReadOnlyList<ResourceTypeDef> ResourceTypes, IReadOnlyList<string> TrackedPaths);

internal sealed record ManifestResult(PluginManifest? Manifest, IReadOnlyDictionary<string, string[]> Errors)
{
    public bool Ok => Manifest is not null && Errors.Count == 0;
}

/// <summary>Validates and reads a plugin manifest (contracts/plugin/manifest.schema.json + plugins/extension-points.schema.json).</summary>
internal static partial class ManifestParser
{
    public const int DefaultHookTimeoutMs = 3000;
    public const int DefaultActionTimeoutMs = 15000;
    public const int DefaultDeployTimeoutMs = 600000;

    [GeneratedRegex(@"^[a-z0-9]+(\.[a-z0-9-]+)+$")]
    private static partial Regex IdPattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"^[a-z][a-z0-9_-]*$")]
    private static partial Regex KeyPattern();

    [GeneratedRegex(@"^[a-z][a-z0-9_.-]*$")]
    private static partial Regex ActionKeyPattern();

    [GeneratedRegex(@"\A[A-Za-z0-9_-][A-Za-z0-9._-]*(/[A-Za-z0-9_-][A-Za-z0-9._-]*)*/?\z")]
    private static partial Regex WorkspacePathPattern();

    public static ManifestResult Parse(JsonElement root)
    {
        var errors = new Dictionary<string, string[]>();
        void Fail(string path, string message) => errors[path] = errors.TryGetValue(path, out var old) ? [.. old, message] : [message];

        if (root.ValueKind != JsonValueKind.Object)
        {
            Fail("manifest", "The manifest must be a JSON object.");
            return new ManifestResult(null, errors);
        }

        if (!root.TryGetProperty("manifest", out var version) || version.ValueKind != JsonValueKind.Number || version.GetInt32() != 1)
        {
            Fail("manifest", "Only manifest version 1 is supported.");
        }

        var id = Str(root, "id");
        if (id is null || !IdPattern().IsMatch(id))
        {
            Fail("id", "Use a reverse-domain id such as com.example.checker.");
        }

        var name = Str(root, "name");
        if (string.IsNullOrWhiteSpace(name))
        {
            Fail("name", "The name is required.");
        }

        var pluginVersion = Str(root, "version");
        if (pluginVersion is null || !VersionPattern().IsMatch(pluginVersion))
        {
            Fail("version", "Use a semantic version such as 1.0.0.");
        }

        string? publisher = null;
        if (root.TryGetProperty("publisher", out var pub) && pub.ValueKind == JsonValueKind.Object)
        {
            publisher = Str(pub, "name");
        }

        if (string.IsNullOrWhiteSpace(publisher))
        {
            Fail("publisher.name", "The publisher name is required.");
        }

        string? baseUrl = null;
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (root.TryGetProperty("endpoint", out var endpoint) && endpoint.ValueKind == JsonValueKind.Object)
        {
            baseUrl = Str(endpoint, "base_url");
            if (baseUrl is null || !IsHttpUrl(baseUrl))
            {
                Fail("endpoint.base_url", "Use an absolute http(s) URL.");
                baseUrl = null;
            }

            ReadStringMap(endpoint, "headers", headers);
        }

        var hooks = new List<HookDef>();
        foreach (var (item, index) in Items(root, "hooks"))
        {
            var path = $"hooks[{index}]";
            var evt = Str(item, "event");
            if (evt is null || !HookEvents.All.Contains(evt))
            {
                Fail(path + ".event", "Unknown hook event.");
                continue;
            }

            var url = Str(item, "url");
            if (url is null || !url.StartsWith('/'))
            {
                Fail(path + ".url", "Use a path relative to endpoint.base_url, starting with /.");
                continue;
            }

            var timeout = Int(item, "timeout_ms") ?? DefaultHookTimeoutMs;
            if (timeout is < 100 or > 30000)
            {
                Fail(path + ".timeout_ms", "Use 100-30000.");
            }

            var mode = Str(item, "failure_mode") ?? "fail_closed";
            if (mode is not ("fail_closed" or "fail_open"))
            {
                Fail(path + ".failure_mode", "Use fail_closed or fail_open.");
            }

            var retries = Int(item, "retries") ?? 0;
            if (retries is < 0 or > 2)
            {
                Fail(path + ".retries", "Use 0-2.");
            }

            var paths = new List<string>();
            if (item.TryGetProperty("match", out var match) && match.ValueKind == JsonValueKind.Object && match.TryGetProperty("paths", out var globs)
                && globs.ValueKind == JsonValueKind.Array)
            {
                paths.AddRange(globs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!));
            }

            if (hooks.Any(x => x.Event == evt && x.Url == url))
            {
                Fail(path, "Duplicate hook.");
                continue;
            }

            hooks.Add(new HookDef(evt, url, timeout, mode == "fail_closed", retries, paths));
        }

        var mcp = new List<McpDef>();
        foreach (var (item, index) in Items(root, "agent_tool_servers"))
        {
            var path = $"agent_tool_servers[{index}]";
            var key = Str(item, "key");
            if (key is null || !KeyPattern().IsMatch(key) || mcp.Any(x => x.Key == key))
            {
                Fail(path + ".key", "Use a unique lowercase key.");
                continue;
            }

            if (!item.TryGetProperty("mcp", out var server) || server.ValueKind != JsonValueKind.Object || Str(server, "url") is not { } mcpUrl || !IsHttpUrl(mcpUrl))
            {
                Fail(path + ".mcp.url", "Use an absolute http(s) URL.");
                continue;
            }

            var tools = server.TryGetProperty("tools", out var toolList) && toolList.ValueKind == JsonValueKind.Array
                ? toolList.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];
            var mcpHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            ReadStringMap(server, "headers", mcpHeaders);
            mcp.Add(new McpDef(key, mcpUrl, tools, mcpHeaders, server.TryGetProperty("run_context", out var context) && context.ValueKind == JsonValueKind.True));
        }

        var actions = new List<ActionDef>();
        foreach (var (item, index) in Items(root, "actions"))
        {
            var path = $"actions[{index}]";
            var key = Str(item, "key");
            var scope = Str(item, "scope");
            var url = Str(item, "url");
            var label = Str(item, "label");
            if (key is null || !ActionKeyPattern().IsMatch(key) || actions.Any(x => x.Key == key))
            {
                Fail(path + ".key", "Use a unique lowercase key.");
                continue;
            }

            if (scope is not ("project" or "task") || url is null || !url.StartsWith('/') || string.IsNullOrWhiteSpace(label))
            {
                Fail(path, "label, a relative url starting with / and scope (project|task) are required.");
                continue;
            }

            var ttl = Int(item, "grant_ttl_seconds") ?? 0;
            if (ttl is < 0 or > 86400)
            {
                Fail(path + ".grant_ttl_seconds", "Use 0-86400.");
            }

            var timeout = Int(item, "timeout_ms") ?? DefaultActionTimeoutMs;
            if (timeout is < 100 or > 120000)
            {
                Fail(path + ".timeout_ms", "Use 100-120000.");
            }

            actions.Add(new ActionDef(key, label, Str(item, "icon"), scope, url, item.TryGetProperty("sensitive", out var s) && s.ValueKind == JsonValueKind.True, ttl, timeout,
                item.TryGetProperty("input_schema", out var inputSchema) && inputSchema.ValueKind == JsonValueKind.Object ? inputSchema.Clone() : null,
                scope == "task" && item.TryGetProperty("task_changes", out var taskChanges) && taskChanges.ValueKind == JsonValueKind.True,
                item.TryGetProperty("delegable", out var delegable) && delegable.ValueKind == JsonValueKind.True));
        }

        var targets = new List<DeployTargetDef>();
        foreach (var (item, index) in Items(root, "deploy_targets"))
        {
            var path = $"deploy_targets[{index}]";
            var type = Str(item, "type");
            if (type is null || !KeyPattern().IsMatch(type) || targets.Any(x => x.Type == type) || Str(item, "url") is not { } url || !url.StartsWith('/') || Str(item, "label") is not { } label)
            {
                Fail(path, "type (unique, lowercase), label and url are required.");
                continue;
            }

            targets.Add(new DeployTargetDef(type, label, url, Int(item, "timeout_ms") ?? DefaultDeployTimeoutMs));
        }

        var resourceTypes = new List<ResourceTypeDef>();
        foreach (var (item, index) in Items(root, "resource_types"))
        {
            var readUrl = Str(item, "read_url");
            if (Str(item, "key") is not { } key || !KeyPattern().IsMatch(key) || resourceTypes.Any(x => x.Key == key)
                || Str(item, "label") is not { Length: > 0 and <= 120 } label
                || Str(item, "process_url") is not { } processUrl || !ResourcePath(processUrl)
                || (item.TryGetProperty("read_url", out _) && (readUrl is null || !ResourcePath(readUrl))))
            {
                Fail($"resource_types[{index}]", "A unique key, label and relative processing path are required.");
                continue;
            }

            resourceTypes.Add(new ResourceTypeDef(key, label, processUrl, readUrl));
        }

        var instructions = new List<InstructionDef>();
        foreach (var (item, index) in Items(root, "agent_instructions"))
        {
            if (Str(item, "key") is not { } key || Str(item, "text") is not { } text || text.Length > 20000 || instructions.Any(x => x.Key == key))
            {
                Fail($"agent_instructions[{index}]", "A unique key and a text up to 20000 characters are required.");
                continue;
            }

            instructions.Add(new InstructionDef(key, text));
        }

        if ((hooks.Count > 0 || actions.Count > 0 || targets.Count > 0 || resourceTypes.Count > 0) && baseUrl is null)
        {
            Fail("endpoint.base_url", "Hooks, actions, deploy targets and resource types need endpoint.base_url.");
        }

        JsonElement? schema = null;
        if (root.TryGetProperty("settings", out var settings) && settings.ValueKind == JsonValueKind.Object
            && settings.TryGetProperty("schema", out var settingsSchema) && settingsSchema.ValueKind == JsonValueKind.Object)
        {
            foreach (var problem in SettingsSchema.ValidateSchema(settingsSchema))
            {
                Fail("settings.schema", problem);
            }

            schema = settingsSchema.Clone();
        }

        var trackedPaths = new HashSet<string>(StringComparer.Ordinal);
        if (root.TryGetProperty("workspace", out var workspace))
        {
            if (workspace.ValueKind != JsonValueKind.Object)
                Fail("workspace", "Use a workspace object.");
            else
            {
                if (workspace.EnumerateObject().Any(property => property.Name != "tracked_paths"))
                    Fail("workspace", "Unknown workspace property.");
                if (workspace.TryGetProperty("tracked_paths", out var paths))
                {
                    if (paths.ValueKind != JsonValueKind.Array || paths.GetArrayLength() > 64)
                        Fail("workspace.tracked_paths", "Use an array of up to 64 workspace directories.");
                    else
                        foreach (var item in paths.EnumerateArray())
                        {
                            var path = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
                            if (path is null || path.Length > 512 || !WorkspacePathPattern().IsMatch(path)
                                || path.Split('/').Contains("node_modules", StringComparer.OrdinalIgnoreCase)
                                || !trackedPaths.Add(path.TrimEnd('/')))
                                Fail("workspace.tracked_paths", "Use unique project-relative directory paths without globs, traversal or dependency directories.");
                        }
                }
            }
        }

        if (errors.Count > 0)
        {
            return new ManifestResult(null, errors);
        }

        return new ManifestResult(new PluginManifest(id!, name!, pluginVersion!, publisher!, baseUrl, headers, hooks, mcp, actions, targets, instructions, schema, resourceTypes, trackedPaths.ToArray()), errors);
    }

    private static bool ResourcePath(string path) =>
        path.Length > 1 && path[0] == '/' && path[1] != '/' && !path.Contains('\\') && !path.Contains('#');

    public static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && !string.IsNullOrEmpty(uri.Host);

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int? Int(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static IEnumerable<(JsonElement Item, int Index)> Items(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var list) || list.ValueKind != JsonValueKind.Array)
        {
            yield break;
        }

        var index = 0;
        foreach (var item in list.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object)
            {
                yield return (item, index);
            }

            index++;
        }
    }

    private static void ReadStringMap(JsonElement element, string name, Dictionary<string, string> target)
    {
        if (element.TryGetProperty(name, out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in map.EnumerateObject().Where(p => p.Value.ValueKind == JsonValueKind.String))
            {
                target[property.Name] = property.Value.GetString()!;
            }
        }
    }
}
