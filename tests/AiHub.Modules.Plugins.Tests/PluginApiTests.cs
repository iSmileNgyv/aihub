using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiHub.BuildingBlocks.Http;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Plugins.Persistence;
using AiHub.Modules.Plugins.Runtime;
using AiHub.Modules.Tenancy.Tests;
using Iso.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Plugins.Tests;

public sealed class PluginApiTests(PluginsApiFactory factory) : IClassFixture<PluginsApiFactory>, IAsyncDisposable
{
    private const string Token = "s3cret-token";
    private static readonly string Project = FakeProjects.Project;
    private readonly FakePlugin plugin = new();

    public async ValueTask DisposeAsync() => await plugin.DisposeAsync();

    private sealed record Installed(Workspace Workspace, string InstallId, string SigningSecret)
    {
        public string TenantId => Workspace.TenantId;
        public TestUser Owner => Workspace.Owner;
    }

    private async Task<Installed> InstallAsync(bool enable = true, bool enableProject = true)
    {
        var workspace = await Workspace.CreateAsync(factory);
        var (status, body) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/plugins", new { manifest_url = plugin.ManifestUrl }, workspace.TenantId);
        Assert.True(status == HttpStatusCode.Created, body.GetRawText());
        var installed = new Installed(workspace, body.GetProperty("id").GetString()!, body.GetProperty("signing_secret").GetString()!);
        if (enable)
        {
            var (settings, text) = await workspace.Owner.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{installed.InstallId}/settings",
                new { values = new { endpoint_token = Token, level = "mid", strict = false, max_files = 50, region = "eu" } }, workspace.TenantId);
            Assert.True(settings == HttpStatusCode.OK, text.GetRawText());
            var (enabled, problem) = await workspace.Owner.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{installed.InstallId}/enabled", new { enabled = true }, workspace.TenantId);
            Assert.True(enabled == HttpStatusCode.OK, problem.GetRawText());
        }

        if (enable && enableProject)
        {
            var (projectStatus, projectBody) = await workspace.Owner.CallAsync(HttpMethod.Put, $"/api/v1/projects/{Project}/plugins/{installed.InstallId}", new { enabled = true }, workspace.TenantId);
            Assert.True(projectStatus == HttpStatusCode.OK, projectBody.GetRawText());
        }

        return installed;
    }

    private async Task<HookOutcome> DispatchAsync(Installed plugin, string evt, object data, string? key = null, string? actor = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IPluginHooks>()
            .DispatchAsync(new HookRequest(plugin.TenantId, Project, evt, JsonSerializer.SerializeToElement(data), key, actor), CancellationToken.None);
    }

    [Fact]
    public async Task Tracked_workspace_paths_require_tenant_and_project_activation()
    {
        var installed = await InstallAsync(enableProject: false);
        await using var scope = factory.Services.CreateAsyncScope();
        var paths = scope.ServiceProvider.GetRequiredService<IPluginWorkspacePaths>();

        Assert.Empty(await paths.GetTrackedPathsAsync(installed.TenantId, Project, default));
        var (enabled, problem) = await installed.Owner.CallAsync(HttpMethod.Put,
            $"/api/v1/projects/{Project}/plugins/{installed.InstallId}", new { enabled = true }, installed.TenantId);
        Assert.True(enabled == HttpStatusCode.OK, problem.GetRawText());
        Assert.Equal(["site/extensions"], await paths.GetTrackedPathsAsync(installed.TenantId, Project, default));
        Assert.Empty(await paths.GetTrackedPathsAsync(installed.TenantId, "another-project", default));
        Assert.Empty(await paths.GetTrackedPathsAsync("another-tenant", Project, default));
    }

    [Fact]
    public async Task Install_validates_the_manifest_and_returns_the_signing_secret_once()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var (badStatus, bad) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/plugins", new { manifest_url = plugin.BaseUrl + "/broken-manifest.json" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badStatus);
        var errors = bad.GetProperty("errors");
        Assert.True(errors.TryGetProperty("id", out _) && errors.TryGetProperty("name", out _) && errors.TryGetProperty("hooks[0].event", out _), bad.GetRawText());

        var (missing, _) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/plugins", new { manifest_url = "not a url" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, missing);

        var (status, body) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/plugins", new { manifest_url = plugin.ManifestUrl }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        Assert.StartsWith("whsec_", body.GetProperty("signing_secret").GetString(), StringComparison.Ordinal);
        Assert.False(body.GetProperty("enabled").GetBoolean());
        var id = body.GetProperty("id").GetString();

        var (_, read) = await workspace.Owner.GetAsync($"/api/v1/plugins/{id}", workspace.TenantId);
        Assert.False(read.TryGetProperty("signing_secret", out _));
        Assert.Equal(FakePlugin.PluginId, read.GetProperty("plugin_id").GetString());

        var (duplicate, _) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/plugins", new { manifest_url = plugin.ManifestUrl }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, duplicate);

        var (rotateStatus, rotated) = await workspace.Owner.CallAsync(HttpMethod.Post, $"/api/v1/plugins/{id}/signing-secret", null, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, rotateStatus);
        Assert.NotEqual(body.GetProperty("signing_secret").GetString(), rotated.GetProperty("signing_secret").GetString());
    }

    [Fact]
    public async Task Only_admins_manage_plugins_and_enabling_needs_the_required_settings()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var viewer = await workspace.AddMemberAsync("viewer");
        var (denied, _) = await viewer.CallAsync(HttpMethod.Post, "/api/v1/plugins", new { manifest_url = plugin.ManifestUrl }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, denied);
        var (listStatus, _) = await viewer.GetAsync("/api/v1/plugins", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, listStatus);

        var (_, created) = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/plugins", new { manifest_url = plugin.ManifestUrl }, workspace.TenantId);
        var id = created.GetProperty("id").GetString();
        var (early, earlyBody) = await workspace.Owner.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{id}/enabled", new { enabled = true }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, early);
        Assert.True(earlyBody.GetProperty("errors").TryGetProperty("values.endpoint_token", out _));

        var (viewerEdit, _) = await viewer.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{id}/settings", new { values = new { endpoint_token = "abcd" } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, viewerEdit);
        var (viewerProject, _) = await viewer.CallAsync(HttpMethod.Put, $"/api/v1/projects/{Project}/plugins/{id}", new { enabled = true }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, viewerProject);
    }

    [Fact]
    public async Task Secrets_are_encrypted_at_rest_never_returned_and_audited_without_values()
    {
        var installed = await InstallAsync();
        var (_, view) = await installed.Owner.GetAsync($"/api/v1/plugins/{installed.InstallId}/settings", installed.TenantId);
        Assert.Contains("endpoint_token", view.GetProperty("secrets_set").EnumerateArray().Select(x => x.GetString()), StringComparer.Ordinal);
        Assert.DoesNotContain(Token, view.GetRawText(), StringComparison.Ordinal);
        Assert.False(view.GetProperty("values").TryGetProperty("endpoint_token", out _));
        Assert.Equal("mid", view.GetProperty("values").GetProperty("level").GetString());

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PluginsDbContext>();
            var row = await db.Settings.AsNoTracking().SingleAsync(x => x.InstallId == installed.InstallId && x.ProjectId == string.Empty);
            Assert.NotEmpty(row.ProtectedSecrets);
            Assert.DoesNotContain(Token, row.ProtectedSecrets, StringComparison.Ordinal);
            Assert.DoesNotContain(Token, row.ValuesJson, StringComparison.Ordinal);
        }

        // Absent / null keeps the secret, an empty string removes it.
        await installed.Owner.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{installed.InstallId}/settings", new { values = new { level = "high", endpoint_token = (string?)null } }, installed.TenantId);
        var (_, kept) = await installed.Owner.GetAsync($"/api/v1/plugins/{installed.InstallId}/settings", installed.TenantId);
        Assert.Single(kept.GetProperty("secrets_set").EnumerateArray());
        var (removeStatus, _) = await installed.Owner.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{installed.InstallId}/settings", new { values = new { endpoint_token = "" } }, installed.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, removeStatus); // required secret cannot be removed

        var (tooShort, shortBody) = await installed.Owner.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{installed.InstallId}/settings", new { values = new { endpoint_token = "ab" } }, installed.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooShort);
        Assert.True(shortBody.GetProperty("errors").TryGetProperty("values.endpoint_token", out _));

        var (_, audit) = await installed.Owner.GetAsync($"/api/v1/plugins/{installed.InstallId}/audit?kind=settings", installed.TenantId);
        var text = audit.GetRawText();
        Assert.Contains("tenant_settings.updated", text, StringComparison.Ordinal);
        Assert.Contains("endpoint_token", text, StringComparison.Ordinal);
        Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_project_may_only_change_allowed_settings_and_only_tighten_them()
    {
        var installed = await InstallAsync();
        var url = $"/api/v1/projects/{Project}/plugins/{installed.InstallId}/settings";
        var (tenantOnly, tenantOnlyBody) = await installed.Owner.CallAsync(HttpMethod.Put, url, new { values = new { region = "us" } }, installed.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tenantOnly);
        Assert.True(tenantOnlyBody.GetProperty("errors").TryGetProperty("values.region", out _));
        var (secret, _) = await installed.Owner.CallAsync(HttpMethod.Put, url, new { values = new { endpoint_token = "other" } }, installed.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, secret);

        // tenant: level=mid, max_files=50 (lower is stricter by default), strict=false
        var (looser, _) = await installed.Owner.CallAsync(HttpMethod.Put, url, new { values = new { level = "low" } }, installed.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, looser);
        var (moreFiles, _) = await installed.Owner.CallAsync(HttpMethod.Put, url, new { values = new { max_files = 80 } }, installed.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, moreFiles);

        var (ok, body) = await installed.Owner.CallAsync(HttpMethod.Put, url, new { values = new { level = "high", max_files = 10, strict = true, note = "for this project" } }, installed.TenantId);
        Assert.True(ok == HttpStatusCode.OK, body.GetRawText());
        var effective = body.GetProperty("effective");
        Assert.Equal("high", effective.GetProperty("level").GetString());
        Assert.Equal(10, effective.GetProperty("max_files").GetInt32());
        Assert.Equal("eu", effective.GetProperty("region").GetString());
        Assert.False(effective.TryGetProperty("endpoint_token", out _));
        Assert.DoesNotContain("region", body.GetProperty("editable_keys").EnumerateArray().Select(x => x.GetString()), StringComparer.Ordinal);
    }

    [Fact]
    public async Task Hooks_deny_revert_and_skip_paths_that_do_not_match_and_are_signed_with_an_idempotency_key()
    {
        var installed = await InstallAsync();
        var denied = await DispatchAsync(installed, HookEvents.FileBeforeWrite, new { task_id = "task_1", path = "src/forbidden.ts" }, "write:1", installed.Owner.Subject);
        Assert.Equal(HookDecision.Deny, denied.Decision);
        Assert.Equal("Writing here is not allowed.", denied.Reason);
        Assert.Equal(FakePlugin.PluginId, denied.PluginId);

        var allowed = await DispatchAsync(installed, HookEvents.FileBeforeWrite, new { task_id = "task_1", path = "src/ok.ts" });
        Assert.True(allowed.IsAllowed);

        var before = plugin.For(installed.TenantId, "/hooks/file-before").Count();
        var skipped = await DispatchAsync(installed, HookEvents.FileBeforeWrite, new { task_id = "task_1", path = "docs/readme.md" });
        Assert.True(skipped.IsAllowed);
        Assert.Equal(before, plugin.For(installed.TenantId, "/hooks/file-before").Count());

        var reverted = await DispatchAsync(installed, HookEvents.FileAfterWrite, new { task_id = "task_1", path = "src/revert-me.ts" });
        Assert.Equal(HookDecision.Revert, reverted.Decision);
        Assert.Equal("Lint failed.", reverted.Reason);

        var call = plugin.For(installed.TenantId, "/hooks/file-before").First();
        Assert.Equal("write:1", call.Headers["Idempotency-Key"]);
        Assert.Equal(HookEvents.FileBeforeWrite, call.Headers["X-AiHub-Event"]);
        Assert.Equal(FakePlugin.PluginId, call.Headers["X-AiHub-Plugin"]);
        Assert.Equal(Token, call.Headers["X-Plugin-Token"]); // {secrets.endpoint_token} filled in
        var signature = call.Headers[PluginTransport.SignatureHeader];
        var timestamp = long.Parse(signature.Split(',')[0]["t=".Length..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(PluginTransport.Sign(installed.SigningSecret, timestamp, call.Body), signature);
        Assert.NotEqual(PluginTransport.Sign("whsec_wrong", timestamp, call.Body), signature);
        Assert.True(Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - timestamp) < 60);
        var envelope = call.Json;
        Assert.Equal(installed.Owner.Subject, envelope.GetProperty("user_id").GetString());
        Assert.True(envelope.GetProperty("actor_is_admin").GetBoolean());
        Assert.Equal("write:1", envelope.GetProperty("idempotency_key").GetString());
        Assert.Equal("mid", envelope.GetProperty("settings").GetProperty("level").GetString());
        Assert.False(envelope.GetProperty("settings").TryGetProperty("endpoint_token", out _));

        var (_, audit) = await installed.Owner.GetAsync($"/api/v1/plugins/{installed.InstallId}/audit?kind=hook", installed.TenantId);
        var entries = audit.GetProperty("items").EnumerateArray().ToList();
        Assert.Contains(entries, e => e.GetProperty("status").GetString() == "denied" && e.GetProperty("idempotency_key").GetString() == "write:1");
        Assert.Contains(entries, e => e.GetProperty("status").GetString() == "reverted");
    }

    [Fact]
    public async Task A_slow_fail_closed_hook_denies_and_a_slow_after_write_reverts_while_fail_open_allows()
    {
        var installed = await InstallAsync();
        var slow = await DispatchAsync(installed, HookEvents.FileBeforeWrite, new { path = "src/slow.ts" });
        Assert.Equal(HookDecision.Deny, slow.Decision);
        Assert.StartsWith("plugin_unavailable", slow.Reason, StringComparison.Ordinal);
        Assert.Equal("timeout", slow.Results[0].Status);

        var hang = await DispatchAsync(installed, HookEvents.FileAfterWrite, new { path = "src/hang.ts" });
        Assert.Equal(HookDecision.Revert, hang.Decision);

        var open = await DispatchAsync(installed, HookEvents.DeployBefore, new { environment_id = "env_1" });
        Assert.True(open.IsAllowed);
        Assert.Equal("error", open.Results[0].Status);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PluginsDbContext>();
        Assert.True(await db.Audit.AnyAsync(x => x.InstallId == installed.InstallId && x.Status == "timeout"));
    }

    [Fact]
    public async Task Retries_reuse_the_idempotency_key_and_notify_hooks_never_block()
    {
        var installed = await InstallAsync();
        var outcome = await DispatchAsync(installed, HookEvents.ProjectAdded, new { name = "Demo" }, "project.added:prj_demo");
        Assert.True(outcome.IsAllowed);
        var calls = plugin.For(installed.TenantId, "/hooks/flaky").ToList();
        Assert.Equal(3, calls.Count);
        Assert.All(calls, c => Assert.Equal("project.added:prj_demo", c.Headers["Idempotency-Key"]));
        Assert.Equal(["1", "2", "3"], calls.Select(c => c.Headers["X-AiHub-Attempt"]));

        var opened = await DispatchAsync(installed, HookEvents.PullRequestOpened, new { pull_request_id = "pr_1" });
        Assert.True(opened.IsAllowed);
        Assert.Single(plugin.For(installed.TenantId, "/hooks/notify"));
    }

    [Fact]
    public async Task Hooks_only_run_for_plugins_enabled_for_the_tenant_and_the_project()
    {
        var notInProject = await InstallAsync(enableProject: false);
        await DispatchAsync(notInProject, HookEvents.PullRequestOpened, new { pull_request_id = "pr_1" });
        Assert.Empty(plugin.For(notInProject.TenantId, "/hooks/notify"));

        var installed = await InstallAsync();
        await installed.Owner.CallAsync(HttpMethod.Put, $"/api/v1/plugins/{installed.InstallId}/enabled", new { enabled = false }, installed.TenantId);
        var outcome = await DispatchAsync(installed, HookEvents.FileBeforeWrite, new { path = "src/forbidden.ts" });
        Assert.True(outcome.IsAllowed);
        Assert.Empty(plugin.For(installed.TenantId, "/hooks/file-before"));
    }

    [Fact]
    public async Task Actions_are_listed_and_a_normal_action_calls_the_plugin()
    {
        var installed = await InstallAsync();
        var (_, list) = await installed.Owner.GetAsync($"/api/v1/projects/{Project}/plugin-actions", installed.TenantId);
        Assert.Equal(4, list.GetProperty("items").GetArrayLength());
        var (_, tasks) = await installed.Owner.GetAsync($"/api/v1/projects/{Project}/plugin-actions?scope=task", installed.TenantId);
        Assert.Equal("wipe_always", Assert.Single(tasks.GetProperty("items").EnumerateArray()).GetProperty("key").GetString());

        var (status, body) = await installed.Owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{Project}/plugin-actions/{installed.InstallId}/restart/invoke",
            new { input = new { force = true } }, installed.TenantId);
        Assert.True(status == HttpStatusCode.OK, body.GetRawText());
        Assert.True(body.GetProperty("restarted").GetBoolean());
        var call = plugin.For(installed.TenantId, "/actions/restart").Single();
        Assert.True(call.Json.GetProperty("input").GetProperty("force").GetBoolean());
        Assert.Equal(installed.Owner.Subject, call.Json.GetProperty("user_id").GetString());
        Assert.True(call.Json.GetProperty("actor_is_admin").GetBoolean());

        var (missing, _) = await installed.Owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{Project}/plugin-actions/{installed.InstallId}/nope/invoke", new { }, installed.TenantId);
        Assert.Equal(HttpStatusCode.NotFound, missing);
        var (viewerStatus, _) = await (await installed.Workspace.AddMemberAsync("viewer")).CallAsync(HttpMethod.Post,
            $"/api/v1/projects/{Project}/plugin-actions/{installed.InstallId}/restart/invoke", new { }, installed.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, viewerStatus);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string tenant, string url, string? challenge = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(new { }) };
        request.Headers.Add(HeaderNames.Tenant, tenant);
        if (challenge is not null)
        {
            request.Headers.Add(StepUp.ChallengeHeader, challenge);
            request.Headers.Add(StepUp.CodeHeader, TestStepUpVerifier.Code);
        }

        return await client.SendAsync(request);
    }

    [Fact]
    public async Task A_sensitive_action_needs_step_up_and_the_grant_lasts_for_its_ttl()
    {
        var installed = await InstallAsync();
        using var client = factory.CreateAuthenticatedClient(installed.Owner.Subject, autoStepUp: false);
        var wipe = $"/api/v1/projects/{Project}/plugin-actions/{installed.InstallId}/wipe/invoke";

        using var first = await SendAsync(client, installed.TenantId, wipe);
        Assert.Equal(428, (int)first.StatusCode);
        var challenge = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challenge").GetString();
        Assert.Empty(plugin.For(installed.TenantId, "/actions/wipe"));

        using var bad = await SendAsync(client, installed.TenantId, wipe, "0".PadRight(64, '0'));
        Assert.Equal(422, (int)bad.StatusCode);

        using var done = await SendAsync(client, installed.TenantId, wipe, challenge);
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Single(plugin.For(installed.TenantId, "/actions/wipe"));

        // The grant (user x project x action, 1 h) skips the second factor next time.
        using var granted = await SendAsync(client, installed.TenantId, wipe);
        Assert.Equal(HttpStatusCode.OK, granted.StatusCode);
        Assert.Equal(2, plugin.For(installed.TenantId, "/actions/wipe").Count());

        // Another user is not covered by it (and another action has its own grant).
        var other = await installed.Workspace.AddMemberAsync("member");
        using var otherClient = factory.CreateAuthenticatedClient(other.Subject, autoStepUp: false);
        using var otherCall = await SendAsync(otherClient, installed.TenantId, wipe);
        Assert.Equal(428, (int)otherCall.StatusCode);
        using var always = await SendAsync(client, installed.TenantId, $"/api/v1/projects/{Project}/plugin-actions/{installed.InstallId}/wipe_always/invoke");
        Assert.Equal(428, (int)always.StatusCode);
    }

    [Fact]
    public async Task Without_a_ttl_every_sensitive_call_asks_again_and_a_short_grant_expires()
    {
        var installed = await InstallAsync();
        using var client = factory.CreateAuthenticatedClient(installed.Owner.Subject, autoStepUp: false);

        var always = $"/api/v1/projects/{Project}/plugin-actions/{installed.InstallId}/wipe_always/invoke";
        for (var i = 0; i < 2; i++)
        {
            using var challenged = await SendAsync(client, installed.TenantId, always);
            Assert.Equal(428, (int)challenged.StatusCode);
            var challenge = (await challenged.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challenge").GetString();
            using var done = await SendAsync(client, installed.TenantId, always, challenge);
            Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        }

        var shortLived = $"/api/v1/projects/{Project}/plugin-actions/{installed.InstallId}/wipe_short/invoke";
        using var first = await SendAsync(client, installed.TenantId, shortLived);
        var token = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("challenge").GetString();
        using var ok = await SendAsync(client, installed.TenantId, shortLived, token);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        await Task.Delay(1300);
        using var expired = await SendAsync(client, installed.TenantId, shortLived);
        Assert.Equal(428, (int)expired.StatusCode);
    }

    [Fact]
    public async Task Agent_extensions_and_deploy_targets_come_from_enabled_plugins_only()
    {
        var installed = await InstallAsync();
        await using var scope = factory.Services.CreateAsyncScope();
        var extensions = await scope.ServiceProvider.GetRequiredService<IPluginAgentExtensions>().GetAsync(installed.TenantId, Project, CancellationToken.None);
        Assert.Contains("Follow the checker rules.", extensions.Instructions, StringComparison.Ordinal);
        var server = Assert.Single(extensions.McpServers);
        Assert.Equal("lint", server.Key);
        Assert.Equal(["lint.run"], server.Tools);
        Assert.Equal("Bearer " + Token, server.Headers["Authorization"]);

        var targets = scope.ServiceProvider.GetRequiredService<IPluginDeployTargets>();
        Assert.Equal("custom", Assert.Single(await targets.ListAsync(installed.TenantId, Project, CancellationToken.None)).Type);
        var result = await targets.DeployAsync(new PluginDeployRequest(installed.TenantId, Project, "dpl_1", "env_1", "staging", "plugin:custom", "branch", "main", "abc", false), CancellationToken.None);
        Assert.NotNull(result);
        Assert.True(result.Succeeded);
        Assert.Equal("https://custom.example/app", result.Url);
        Assert.Equal(["uploaded", "switched"], result.Log);
        Assert.Null(await targets.DeployAsync(new PluginDeployRequest(installed.TenantId, Project, "dpl_2", "env_1", "staging", "plugin:unknown", "branch", "main", null, false), CancellationToken.None));

        var none = await InstallAsync(enableProject: false);
        Assert.Same(PluginAgentExtensions.None, await scope.ServiceProvider.GetRequiredService<IPluginAgentExtensions>().GetAsync(none.TenantId, Project, CancellationToken.None));
    }

    [Fact]
    public async Task A_notification_with_the_same_idempotency_key_reaches_the_plugin_once()
    {
        var installed = await InstallAsync();
        await DispatchAsync(installed, HookEvents.TaskStarted, new { task_id = "tsk_1", status = "started" }, "task.started:tsk_1");
        await DispatchAsync(installed, HookEvents.TaskStarted, new { task_id = "tsk_1", status = "started", task_status = "running" }, "task.started:tsk_1");
        await DispatchAsync(installed, HookEvents.TaskStarted, new { task_id = "tsk_2", status = "started" }, "task.started:tsk_2");
        Assert.Equal(2, plugin.Calls.Count(x => x.Path == "/hooks/notify" && x.Tenant == installed.TenantId));
    }

    [Fact]
    public async Task Removing_a_project_clears_its_plugin_enables_and_settings()
    {
        var installed = await InstallAsync();
        await installed.Owner.CallAsync(HttpMethod.Put, $"/api/v1/projects/{Project}/plugins/{installed.InstallId}/settings", new { values = new { note = "x" } }, installed.TenantId);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<PluginsDbContext>();
        Assert.True(await db.ProjectEnables.AnyAsync(x => x.TenantId == installed.TenantId && x.ProjectId == Project));

        await scope.ServiceProvider.GetRequiredService<IPluginProjectLifecycle>().ProjectRemovedAsync(installed.TenantId, Project, CancellationToken.None);

        Assert.False(await db.ProjectEnables.AsNoTracking().AnyAsync(x => x.TenantId == installed.TenantId && x.ProjectId == Project));
        Assert.False(await db.Settings.AsNoTracking().AnyAsync(x => x.TenantId == installed.TenantId && x.ProjectId == Project));
        var outcome = await DispatchAsync(installed, HookEvents.FileBeforeWrite, new { path = "src/forbidden.ts" });
        Assert.True(outcome.IsAllowed);
        Assert.Empty(outcome.Results);
    }

    [Fact]
    public async Task Project_added_reaches_the_plugin_with_the_project_name()
    {
        var installed = await InstallAsync();
        var outcome = await DispatchAsync(installed, HookEvents.ProjectAdded, new { name = "Demo" }, "project.added:" + Project);
        Assert.Equal("ok", Assert.Single(outcome.Results).Status);
        Assert.Contains(plugin.Calls, x => x.Path == "/hooks/flaky" && x.Json.GetProperty("data").GetProperty("name").GetString() == "Demo");
    }
}
