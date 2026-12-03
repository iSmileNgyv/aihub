using System.Net;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Runners.Persistence;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Runners.Tests;

[Collection(SharedApiHost.Name)]
public sealed class RunnerApiTests(AiHubApiFactory factory)
{
    private const string Runners = "/api/v1/runners";

    [Fact]
    public async Task Enrollment_token_is_one_time_and_returns_identity_and_keys()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var token = await FakeRunner.CreateTokenAsync(workspace.Owner, workspace.TenantId);

        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        Assert.StartsWith("rnr_", runner.RunnerId, StringComparison.Ordinal);
        Assert.Equal(workspace.TenantId, runner.TenantId);
        Assert.Equal(32, Convert.FromBase64String(runner.HubSigningKey).Length);

        // The token was a different one; reuse the first token twice.
        using var client = factory.CreateClient();
        var (_, publicKey) = AiHub.Modules.Runners.Crypto.Ed25519.Generate();
        object Body() => new { enroll_token = token, public_key = publicKey, kind = "station", version = "1", capabilities = new[] { "fs.tree" }, host = new { os = "linux", arch = "arm64" } };
        using var first = await client.PostAsJsonAsyncCompat("/runner/v1/enroll", Body());
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var second = await client.PostAsJsonAsyncCompat("/runner/v1/enroll", Body());
        Assert.Equal(HttpStatusCode.Unauthorized, second.StatusCode);
        Assert.Equal("unauthorized", JsonDocument.Parse(await second.Content.ReadAsStringAsync()).RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Enrollment_rejects_expired_tokens_bad_keys_and_wrong_kind()
    {
        var workspace = await Workspace.CreateAsync(factory);
        using var client = factory.CreateClient();
        var (_, publicKey) = AiHub.Modules.Runners.Crypto.Ed25519.Generate();

        var expired = await FakeRunner.CreateTokenAsync(workspace.Owner, workspace.TenantId);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<RunnersDbContext>();
            var hash = Features.CreateEnrollment.CreateEnrollmentHandler.HashToken(expired);
            await db.EnrollmentTokens.Where(x => x.TokenHash == hash)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }

        using var late = await client.PostAsJsonAsyncCompat("/runner/v1/enroll", new { enroll_token = expired, public_key = publicKey, kind = "station" });
        Assert.Equal(HttpStatusCode.Unauthorized, late.StatusCode);

        var token = await FakeRunner.CreateTokenAsync(workspace.Owner, workspace.TenantId);
        using var badKey = await client.PostAsJsonAsyncCompat("/runner/v1/enroll", new { enroll_token = token, public_key = "AAAA", kind = "station" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badKey.StatusCode);
        using var wrongKind = await client.PostAsJsonAsyncCompat("/runner/v1/enroll", new { enroll_token = token, public_key = publicKey, kind = "render" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongKind.StatusCode);
        using var unknown = await client.PostAsJsonAsyncCompat("/runner/v1/enroll", new { enroll_token = "enr_nope", public_key = publicKey, kind = "station" });
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    [Fact]
    public async Task Creating_tokens_and_listing_runners_need_permissions()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var viewer = await workspace.AddMemberAsync(BuiltInRoles.Viewer);
        var denied = await viewer.CallAsync(HttpMethod.Post, $"{Runners}/enrollments", new { kind = "station" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        var list = await viewer.GetAsync(Runners, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, list.Status);
        var metrics = await viewer.GetAsync($"{Runners}/rnr_x/metrics", workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, metrics.Status);

        var invalid = await workspace.Owner.CallAsync(HttpMethod.Post, $"{Runners}/enrollments", new { kind = "toaster" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.Status);

        var created = await workspace.Owner.CallAsync(HttpMethod.Post, $"{Runners}/enrollments", new { kind = "station", name = "Home" }, workspace.TenantId);
        Assert.StartsWith("enr_", created.Body.GetProperty("enroll_token").GetString(), StringComparison.Ordinal);
        Assert.Contains(created.Body.GetProperty("enroll_token").GetString()!, created.Body.GetProperty("install_command").GetString()!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Reconnect_after_a_lost_connection_is_accepted_and_online_without_a_heartbeat()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var before = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        await before.ConnectAsync();

        // The old hub process is gone but its connection was never closed cleanly (stale "connected" state).
        await using var after = new FakeRunner(factory) { Capabilities = before.Capabilities };
        after.CopyIdentity(before);
        Assert.Equal("ready", (await after.ConnectAsync()).GetProperty("type").GetString());

        var online = await workspace.Owner.GetAsync($"{Runners}/{before.RunnerId}", workspace.TenantId);
        Assert.Equal("online", online.Body.GetProperty("status").GetString());

        // The stale connection ending must not flip the new one offline.
        await before.DropAsync();
        await Task.Delay(300);
        var still = await workspace.Owner.GetAsync($"{Runners}/{before.RunnerId}", workspace.TenantId);
        Assert.Equal("online", still.Body.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Auth_succeeds_with_valid_signature_and_runner_shows_online_then_offline()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);

        var offline = await workspace.Owner.GetAsync($"{Runners}/{runner.RunnerId}", workspace.TenantId);
        Assert.Equal("offline", offline.Body.GetProperty("status").GetString());

        var ready = await runner.ConnectAsync();
        Assert.Equal("ready", ready.GetProperty("type").GetString());
        Assert.Empty(ready.GetProperty("leases").EnumerateArray());

        var online = await workspace.Owner.GetAsync($"{Runners}/{runner.RunnerId}", workspace.TenantId);
        Assert.Equal("online", online.Body.GetProperty("status").GetString());
        Assert.Equal("vps-1", online.Body.GetProperty("host").GetProperty("hostname").GetString());
        Assert.Contains(online.Body.GetProperty("capabilities").EnumerateArray(), x => x.GetString() == "exec.run");

        var list = await workspace.Owner.GetAsync(Runners, workspace.TenantId);
        Assert.Single(list.Body.EnumerateArray());

        // Another tenant must not see it.
        var other = await workspace.Owner.CreateTenantAsync("Elsewhere");
        Assert.Empty((await workspace.Owner.GetAsync(Runners, other)).Body.EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await workspace.Owner.GetAsync($"{Runners}/{runner.RunnerId}", other)).Status);

        await runner.DropAsync();
        await Eventually(async () =>
            (await workspace.Owner.GetAsync($"{Runners}/{runner.RunnerId}", workspace.TenantId)).Body.GetProperty("status").GetString() == "offline");
    }

    [Fact]
    public async Task Auth_fails_with_wrong_signature_unknown_runner_and_revoked_runner()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);

        var (otherKey, _) = AiHub.Modules.Runners.Crypto.Ed25519.Generate();
        var bad = await runner.ConnectAsync(signWith: otherKey);
        Assert.Equal(4401, bad.GetProperty("code").GetInt32());

        await using var ghost = new FakeRunner(factory);
        var unknown = await ghost.ConnectAsync(signWith: otherKey, runnerId: "rnr_01J00000000000000000000000");
        Assert.Equal(4401, unknown.GetProperty("code").GetInt32());

        // Revoking closes the live connection with 4401 and blocks later auth.
        var ready = await runner.ConnectAsync();
        Assert.Equal("ready", ready.GetProperty("type").GetString());
        var revoke = await workspace.Owner.CallAsync(HttpMethod.Delete, $"{Runners}/{runner.RunnerId}", null, workspace.TenantId);
        Assert.Equal(HttpStatusCode.NoContent, revoke.Status);
        Assert.Equal(4401, (await runner.ReceiveTypeAsync("__close")).GetProperty("code").GetInt32());
        var revoked = await workspace.Owner.GetAsync($"{Runners}/{runner.RunnerId}", workspace.TenantId);
        Assert.Equal("revoked", revoked.Body.GetProperty("status").GetString());

        await using var again = new FakeRunner(factory) { };
        var after = await runner.ConnectAsync();
        Assert.Equal(4401, after.GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Server_inspection_requires_permission_and_runner_tenant_ownership()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var viewer = await workspace.AddMemberAsync("viewer");
        var other = await workspace.Owner.CreateTenantAsync("Other workspace");
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        var root = $"{Runners}/{runner.RunnerId}";
        foreach (var route in new[] { "/files?path=/", "/docker/containers" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync(root + route, workspace.TenantId)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await workspace.Owner.GetAsync(root + route, other)).Status);
            Assert.Equal(HttpStatusCode.OK, (await workspace.Owner.GetAsync(root + route, workspace.TenantId)).Status);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await workspace.Owner.GetAsync(root + "/files?path=%2F..%2Foutside", workspace.TenantId)).Status);
    }

    [Fact]
    public async Task Ping_updates_load_and_metrics_and_gets_pong()
    {
        var workspace = await Workspace.CreateAsync(factory);
        await using var runner = await FakeRunner.EnrollAsync(factory, workspace.Owner, workspace.TenantId);
        await runner.ConnectAsync();

        await runner.SendAsync(new { type = "ping", load = new { running = 2, cpu = 0.5, cpu_count = 8, mem = 0.25, disk_free = 123456, mem_total = 2000000000L, mem_used = 1240000000L, disk_total = 100000000000L, disk_used = 40000000000L }, jobs = Array.Empty<object>() });
        await runner.ReceiveTypeAsync("pong");

        var got = await workspace.Owner.GetAsync($"{Runners}/{runner.RunnerId}", workspace.TenantId);
        Assert.Equal(2, got.Body.GetProperty("load").GetProperty("running").GetInt32());
        Assert.Equal(0.5, got.Body.GetProperty("load").GetProperty("cpu").GetDouble());
        Assert.NotEqual(JsonValueKind.Null, got.Body.GetProperty("last_seen_at").ValueKind);

        var metricsUrl = $"{Runners}/{runner.RunnerId}/metrics?range=15m";
        // Pong acknowledges the persisted heartbeat; the history sample is written afterwards.
        await Eventually(async () => (await workspace.Owner.GetAsync(metricsUrl, workspace.TenantId))
            .Body.GetProperty("series").GetArrayLength() > 0);
        var metrics = await workspace.Owner.GetAsync(metricsUrl, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, metrics.Status);
        Assert.Equal(8, got.Body.GetProperty("load").GetProperty("cpu_count").GetInt32());
        Assert.Equal(8, metrics.Body.GetProperty("current").GetProperty("cpu_count").GetInt32());
        Assert.Equal(50, metrics.Body.GetProperty("current").GetProperty("cpu_percent").GetDouble());
        Assert.Equal(1_240_000_000L, metrics.Body.GetProperty("current").GetProperty("mem_used_bytes").GetInt64());
        Assert.Equal(2_000_000_000L, metrics.Body.GetProperty("current").GetProperty("mem_total_bytes").GetInt64());
        Assert.Equal(40_000_000_000L, metrics.Body.GetProperty("current").GetProperty("disk_used_bytes").GetInt64());
        Assert.Equal(2_000_000_000L, got.Body.GetProperty("load").GetProperty("mem_total_bytes").GetInt64());
        Assert.NotEmpty(metrics.Body.GetProperty("series").EnumerateArray());

        var server = await workspace.Owner.GetAsync("/api/v1/server/metrics", workspace.TenantId);
        Assert.Equal(1, server.Body.GetProperty("runners").GetProperty("online").GetInt32());
        var projects = await workspace.Owner.GetAsync($"{Runners}/{runner.RunnerId}/projects", workspace.TenantId);
        Assert.Empty(projects.Body.GetProperty("projects").EnumerateArray());
    }

    internal static async Task Eventually(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 50; i++)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.True(await condition(), "Condition was not met in time.");
    }
}
