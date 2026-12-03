using System.Text.Json;
using AiHub.Modules.Plugins.Domain;
using AiHub.Modules.Plugins.Runtime;

namespace AiHub.Modules.Plugins.Tests;

public sealed class PluginUnitTests
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Fact]
    public void The_tabus_manifest_is_valid()
    {
        var result = ManifestParser.Parse(J("""
{
  "manifest": 1,
  "id": "net.tabus.core-v3",
  "name": "Tabus core_v3",
  "version": "1.0.0",
  "publisher": { "name": "Tabus", "key_id": "tabus" },
  "endpoint": {
    "base_url": "https://vmi3224708.contaboserver.net",
    "headers": { "X-Tabus-Guard-Key": "{secrets.guard_key}" }
  },
  "hooks": [
    { "event": "agent.file.before_write", "url": "/hooks/write", "failure_mode": "fail_closed", "retries": 1 },
    { "event": "agent.file.after_write", "url": "/hooks/write", "failure_mode": "fail_closed", "retries": 1 }
  ],
  "agent_instructions": [
    { "key": "core_v3", "text": "Use tabus_pull before editing. Write core_v3 object PHP only at mod*/{forms,files,functions,validations}/<object_key>.php under the configured workbench. Use the existing object key. Manage translations and fixed lists through the test DB. Run tabus_test, share its plan and conflict diffs, then use tabus_push to validate the plan. The user applies it via the signed Push action with the plan ID and the exact tables hash when required." }
  ],
  "agent_tool_servers": [
    { "key": "tabus", "mcp": { "url": "https://vmi3224708.contaboserver.net/mcp", "run_context": true,
      "tools": ["tabus_pull", "tabus_test", "tabus_push", "tabus_status"] } }
  ],
  "actions": [
    { "key": "push", "label": "Push tested changes", "scope": "task", "url": "/actions/push", "sensitive": true, "grant_ttl_seconds": 7200, "timeout_ms": 120000,
      "input_schema": { "type": "object", "required": ["plan_id"], "properties": {
        "plan_id": { "type": "string", "title": "Plan ID" }, "approve_tables": { "type": "string", "title": "Approved tables hash" }
      } } },
    { "key": "pull_overwrite", "label": "Overwrite local conflicts", "scope": "task", "url": "/actions/pull_overwrite", "sensitive": true, "grant_ttl_seconds": 7200, "timeout_ms": 120000,
      "input_schema": { "type": "object", "required": ["conflict_id"], "properties": { "conflict_id": { "type": "string", "title": "Pull conflict ID" } } } }
  ],
  "settings": {
    "schema": {
      "type": "object",
      "properties": {
        "dev_url": { "type": "string", "title": "Dev SSH URL" },
        "dev_user_id": { "type": "string", "title": "Dev user ID", "pattern": "^[A-Za-z0-9]{1,40}$" },
        "guard_url": { "type": "string", "title": "Guard HTTPS URL" },
        "guard_key": { "type": "string", "title": "Guard broker Ed25519 seed (Base64)", "secret": true },
        "solution": { "type": "string", "pattern": "^[a-z0-9_]{1,40}$", "x-project": "any" },
        "branch": { "type": "string", "default": "main", "pattern": "^[A-Za-z0-9._/-]{1,100}$", "x-project": "any" },
        "tracked_tables": { "type": "array", "default": [], "items": { "type": "string", "pattern": "^[A-Za-z0-9_]+$" }, "x-project": "tighten", "x-stricter": "subset" }
      }
    }
  }
}

"""));
        Assert.True(result.Ok, string.Join("; ", result.Errors.Select(e => e.Key + ": " + string.Join(",", e.Value))));
    }

    [Fact]
    public void A_manifest_with_only_hooks_is_valid_and_defaults_apply()
    {
        var result = ManifestParser.Parse(J("""
            {"manifest":1,"id":"com.acme.guard","name":"Guard","version":"1.0.0","publisher":{"name":"Acme"},
             "endpoint":{"base_url":"https://guard.acme.test"},"hooks":[{"event":"deploy.before","url":"/d"}]}
            """));
        Assert.True(result.Ok);
        var hook = Assert.Single(result.Manifest!.Hooks);
        Assert.True(hook.FailClosed);
        Assert.Equal(ManifestParser.DefaultHookTimeoutMs, hook.TimeoutMs);
        Assert.Equal(0, hook.Retries);
    }

    [Fact]
    public void Workspace_directories_are_normalized()
    {
        var result = ManifestParser.Parse(J("""
            {"manifest":1,"id":"com.acme.guard","name":"Guard","version":"1.0.0","publisher":{"name":"Acme"},
             "workspace":{"tracked_paths":["site/extensions/","site/entities"]}}
            """));
        Assert.True(result.Ok);
        Assert.Equal(["site/extensions", "site/entities"], result.Manifest!.TrackedPaths);
    }

    [Theory]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"},"workspace":{"tracked_paths":["../outside"]}}""", "workspace.tracked_paths")]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"},"workspace":{"tracked_paths":["site/custom","site/custom/"]}}""", "workspace.tracked_paths")]
    [InlineData("""{"manifest":2,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"}}""", "manifest")]
    [InlineData("""{"manifest":1,"id":"Bad","name":"x","version":"1.0.0","publisher":{"name":"p"}}""", "id")]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0","publisher":{"name":"p"}}""", "version")]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"},"hooks":[{"event":"deploy.before","url":"/d"}]}""", "endpoint.base_url")]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"},"endpoint":{"base_url":"https://x.test"},"hooks":[{"event":"deploy.before","url":"/d","timeout_ms":5}]}""", "hooks[0].timeout_ms")]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"},"endpoint":{"base_url":"https://x.test"},"hooks":[{"event":"deploy.before","url":"https://evil.test/d"}]}""", "hooks[0].url")]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"},"endpoint":{"base_url":"https://x.test"},"actions":[{"key":"a","label":"A","scope":"world","url":"/a"}]}""", "actions[0]")]
    [InlineData("""{"manifest":1,"id":"a.b","name":"x","version":"1.0.0","publisher":{"name":"p"},"settings":{"schema":{"type":"object","properties":{"s":{"type":"integer","secret":true}}}}}""", "settings.schema")]
    public void Invalid_manifests_are_rejected_with_the_field_path(string json, string field)
    {
        var result = ManifestParser.Parse(J(json));
        Assert.False(result.Ok);
        Assert.Contains(field, result.Errors.Keys);
    }

    [Fact]
    public void Settings_values_are_checked_against_the_schema()
    {
        var schema = J("""{"type":"object","required":["a"],"properties":{"a":{"type":"string","minLength":2},"n":{"type":"integer","minimum":1,"maximum":5},"e":{"enum":["x","y"],"type":"string"}}}""");
        var errors = SettingsSchema.Validate(schema, new Dictionary<string, JsonElement> { ["a"] = J("\"z\""), ["n"] = J("9"), ["e"] = J("\"q\""), ["u"] = J("1") }, true);
        Assert.Equal(["values.a", "values.e", "values.n", "values.u"], errors.Keys.Order());
        Assert.Empty(SettingsSchema.Validate(schema, new Dictionary<string, JsonElement> { ["a"] = J("\"ok\"") }, true));
        Assert.Contains("values.a", SettingsSchema.Validate(schema, new Dictionary<string, JsonElement>(), true).Keys);
    }

    [Theory]
    [InlineData("""{"type":"boolean"}""", "false", "true", true)]
    [InlineData("""{"type":"boolean"}""", "true", "false", false)]
    [InlineData("""{"type":"integer"}""", "10", "5", true)]
    [InlineData("""{"type":"integer"}""", "10", "11", false)]
    [InlineData("""{"type":"integer","x-stricter":"higher"}""", "10", "11", true)]
    [InlineData("""{"type":"array"}""", """["a","b"]""", """["a"]""", true)]
    [InlineData("""{"type":"array"}""", """["a"]""", """["a","c"]""", false)]
    [InlineData("""{"type":"string","enum":["low","mid","high"]}""", "\"mid\"", "\"high\"", true)]
    [InlineData("""{"type":"string","enum":["low","mid","high"]}""", "\"mid\"", "\"low\"", false)]
    public void A_project_can_only_move_a_tighten_setting_in_the_stricter_direction(string property, string tenant, string project, bool allowed) =>
        Assert.Equal(allowed, SettingsSchema.IsTighter(J(property), J(tenant), J(project)));

    [Theory]
    [InlineData("src/**", "src/a/b/c.ts", true)]
    [InlineData("src/**", "docs/a.ts", false)]
    [InlineData("**/*.md", "a/b/readme.md", true)]
    [InlineData("**/*.md", "readme.md", true)]
    [InlineData("*.ts", "a/b.ts", false)]
    [InlineData("src/?.ts", "src/a.ts", true)]
    public void Globs_match_paths(string pattern, string path, bool expected) => Assert.Equal(expected, Glob.Matches(pattern, path));

    [Fact]
    public void The_signature_covers_the_timestamp_and_the_body()
    {
        var body = "{\"a\":1}"u8.ToArray();
        var signature = PluginTransport.Sign("secret", 1700000000, body);
        Assert.StartsWith("t=1700000000,v1=", signature, StringComparison.Ordinal);
        Assert.Equal(signature, PluginTransport.Sign("secret", 1700000000, body));
        Assert.NotEqual(signature, PluginTransport.Sign("secret", 1700000001, body));
        Assert.NotEqual(signature, PluginTransport.Sign("secret", 1700000000, "{\"a\":2}"u8));
    }

    [Theory]
    [InlineData("127.0.0.1", true)]
    [InlineData("10.1.2.3", true)]
    [InlineData("192.168.0.9", true)]
    [InlineData("169.254.169.254", true)]
    [InlineData("::1", true)]
    [InlineData("8.8.8.8", false)]
    public void Private_addresses_are_recognised(string address, bool isPrivate) =>
        Assert.Equal(isPrivate, PluginTransport.IsPrivate(System.Net.IPAddress.Parse(address)));
}
