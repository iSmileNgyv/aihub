using System.Text.Json;
using System.Net;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Features;
using AiHub.Modules.Models.Persistence;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Models.Tests;

public sealed class AccountSelectionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);

    private static ModelAccount Account(string id, string status = "active", DateTimeOffset? used = null, DateTimeOffset? until = null) =>
        new() { Id = id, Provider = ModelProviders.Codex, Label = id, ProtectedCredential = "x", Status = status, LastUsedAt = used, RateLimitedUntil = until, CreatedAt = Now };

    [Fact]
    public void Picks_least_recently_used_active_account_and_never_used_first()
    {
        var accounts = new[] { Account("b", used: Now.AddHours(-1)), Account("a", used: Now.AddHours(-5)), Account("c") };
        Assert.Equal("c", AccountSelection.Pick(accounts, ModelProviders.Codex, Now, [])!.Id);
        Assert.Equal("a", AccountSelection.Pick(accounts, ModelProviders.Codex, Now, ["c"])!.Id);
    }

    [Fact]
    public void Skips_limited_expired_disabled_excluded_and_other_engines_but_recovers_after_reset()
    {
        var accounts = new[]
        {
            Account("limited", "rate_limited", until: Now.AddMinutes(30)), Account("expired", "expired"), Account("off", "disabled"),
            Account("recovered", "rate_limited", used: Now.AddDays(-1), until: Now.AddMinutes(-1)),
        };
        Assert.Equal("recovered", AccountSelection.Pick(accounts, ModelProviders.Codex, Now, [])!.Id);
        Assert.Null(AccountSelection.Pick(accounts, ModelProviders.Codex, Now, ["recovered"]));
        Assert.Null(AccountSelection.Pick(accounts, ModelProviders.Gemini, Now, []));
    }

    [Theory]
    [InlineData(ModelProviders.ClaudeCode, ModelAuthKinds.OAuthToken, "sk-ant-oat01-tok", "CLAUDE_CODE_OAUTH_TOKEN")]
    [InlineData(ModelProviders.ClaudeCode, ModelAuthKinds.ApiKey, "sk-ant-api", "ANTHROPIC_API_KEY")]
    [InlineData(ModelProviders.Codex, ModelAuthKinds.AuthFile, "{}", "AIHUB_CODEX_AUTH_JSON")]
    [InlineData(ModelProviders.Codex, ModelAuthKinds.ApiKey, "sk", "OPENAI_API_KEY")]
    [InlineData(ModelProviders.Gemini, ModelAuthKinds.ApiKey, "k", "GEMINI_API_KEY")]
    public void Maps_credentials_to_secret_environment(string provider, string kind, string credential, string variable)
    {
        var account = new ModelAccount { Id = "a", Provider = provider, AuthKind = kind, Label = "a", ProtectedCredential = "x" };
        Assert.Equal(credential, AccountSelection.Env(account, credential)[variable]);
    }

    [Theory]
    [InlineData("sk-ant-oat01-AbCd_-123", true)]
    [InlineData("  sk-ant-oat01-AbCd  ", true)]
    [InlineData("sk-ant-ort01-refresh", false)]
    [InlineData("sk-ant-oat01-ab\ncd", false)]
    [InlineData("tok", false)]
    [InlineData("  ", false)]
    public void Claude_oauth_tokens_must_be_single_line_access_tokens(string credential, bool usable)
    {
        var account = new ModelAccount { Id = "a", Provider = ModelProviders.ClaudeCode, AuthKind = ModelAuthKinds.OAuthToken, Label = "a", ProtectedCredential = "x" };
        Assert.Equal(usable, AccountSelection.UsableCredential(account, credential));
    }

    [Theory]
    [InlineData("Not logged in · Please run /login", true)]
    [InlineData("Failed to authenticate. API Error: 401 OAuth access token is invalid.", true)]
    [InlineData("tests passed", false)]
    public void Detects_rejected_claude_login_as_expired_credential(string text, bool expired) =>
        Assert.Equal(expired, AgentLimitDetector.CredentialExpired(text));

    [Theory]
    [InlineData("You've hit your usage limit. Try again at Nov 28th, 2026 3:12 PM.", true, 2026, 11, 28, 15, 12)]
    [InlineData("Claude AI usage limit reached|1796040000", true, 2026, 11, 30, 12, 0)]
    [InlineData("5-hour limit reached - resets 3pm", true, 2026, 11, 26, 15, 0)]
    [InlineData("rate limit exceeded", true, 0, 0, 0, 0, 0)]
    [InlineData("429 RESOURCE_EXHAUSTED: agy model quota exceeded", true, 0, 0, 0, 0, 0)]
    [InlineData("tests passed", false, 0, 0, 0, 0, 0)]
    public void Detects_limits_and_reset_times(string text, bool limited, int year, int month, int day, int hour, int minute)
    {
        var limit = AgentLimitDetector.Detect(text, Now);
        Assert.Equal(limited, limit is not null);
        if (limit?.ResetsAt is { } at && year > 0)
        {
            Assert.Equal(new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero), at);
        }
    }

    [Theory]
    [InlineData("Your quota will reset after 1h2m", 3720)]
    [InlineData("RESOURCE_EXHAUSTED: retryDelay=19s", 19)]
    public void Detects_compact_reset_durations(string text, int seconds)
    {
        Assert.Equal(Now.AddSeconds(seconds), AgentLimitDetector.Detect(text, Now)!.ResetsAt);
    }

    [Fact]
    public void Detects_relative_reset()
    {
        Assert.Equal(Now.AddMinutes(135), AgentLimitDetector.Detect("usage limit reached, resets in 2 hours 15 minutes", Now)!.ResetsAt);
    }
}

[Collection(SharedApiHost.Name)]
public sealed class AgentAccountPoolTests(AiHubApiFactory factory)
{
    private const string Admin = "/api/v1/admin/agent-accounts";

    private async Task<(IServiceScope Scope, ModelsDbContext Db, ModelCredentialResolver Resolver, CredentialVault Vault)> OpenAsync(string provider)
    {
        var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ModelsDbContext>();
        await db.Accounts.Where(x => x.TenantId == null && x.Provider == provider).ExecuteDeleteAsync();
        return (scope, db, scope.ServiceProvider.GetRequiredService<ModelCredentialResolver>(), scope.ServiceProvider.GetRequiredService<CredentialVault>());
    }

    private static async Task<ModelAccount> AddAsync(ModelsDbContext db, CredentialVault vault, string provider, string secret, string? tenant = null, string? owner = null, string kind = ModelAuthKinds.ApiKey)
    {
        var id = "mac_" + Guid.NewGuid().ToString("N");
        var account = new ModelAccount
        {
            Id = id, TenantId = tenant, OwnerUserId = owner, Provider = provider, Label = id, AuthKind = kind,
            ProtectedCredential = vault.Protect(tenant, id, secret), CreatedAt = DateTimeOffset.UtcNow,
        };
        db.Accounts.Add(account);
        await db.SaveChangesAsync();
        return account;
    }

    private static async Task SubscribeAsync(ModelsDbContext db, string userId, string[]? engines = null, double five = 100, double weekly = 100)
    {
        var plan = new SubscriptionPlan
        {
            Id = "spl_" + Guid.NewGuid().ToString("N"), Name = "t",
            Engines = engines ?? [ModelProviders.ClaudeCode, ModelProviders.Codex, ModelProviders.Gemini],
            FiveHourSharePercent = five, WeeklySharePercent = weekly,
        };
        await db.UserSubscriptions.Where(x => x.UserId == userId).ExecuteDeleteAsync();
        await db.PoolUsage.Where(x => x.UserId == userId).ExecuteDeleteAsync();
        db.SubscriptionPlans.Add(plan);
        db.UserSubscriptions.Add(new UserSubscription { UserId = userId, PlanId = plan.Id, ExpiresAt = DateTimeOffset.UtcNow.AddDays(10) });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Unusable_tenant_credential_is_expired_with_a_clear_message_and_never_falls_back_to_the_station_login()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.ClaudeCode);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var user = Subject.ForUser(tenant, "usr_1");
        var bad = await AddAsync(db, vault, ModelProviders.ClaudeCode, "sk-ant-ort01-refresh-token", tenant, user.Id, ModelAuthKinds.OAuthToken);

        var none = await resolver.ResolveAsync(user, ModelProviders.ClaudeCode, null, null, [], default);
        Assert.Equal(CredentialSource.Unavailable, none.Source);
        Assert.Equal(ModelAccountWaitCodes.AccountUnusable, none.ReasonCode);
        Assert.Contains("Reconnect", none.Reason, StringComparison.Ordinal);
        Assert.Equal(ModelAccountStatuses.Expired, (await db.Accounts.AsNoTracking().SingleAsync(x => x.Id == bad.Id)).Status);

        var good = await AddAsync(db, vault, ModelProviders.ClaudeCode, "sk-ant-oat01-good", tenant, user.Id, ModelAuthKinds.OAuthToken);
        var ok = await resolver.ResolveAsync(user, ModelProviders.ClaudeCode, null, null, [], default);
        Assert.Equal(CredentialSource.Own, ok.Source);
        Assert.Equal(good.Id, ok.AccountId);
        Assert.Equal("sk-ant-oat01-good", ok.Env["CLAUDE_CODE_OAUTH_TOKEN"]);
    }

    [Fact]
    public async Task Own_account_wins_over_the_pool_and_pool_rotates_on_rate_limit()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.Codex);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var user = Subject.ForUser(tenant, "usr_1");
        await SubscribeAsync(db, "usr_1");
        await SubscribeAsync(db, "usr_2");
        var a = await AddAsync(db, vault, ModelProviders.Codex, "pool-a");
        var b = await AddAsync(db, vault, ModelProviders.Codex, "pool-b");

        var first = await resolver.ResolveAsync(user, ModelProviders.Codex, null, null, [], default);
        Assert.Equal(CredentialSource.Pool, first.Source);
        var second = await resolver.ResolveAsync(user, ModelProviders.Codex, null, null, [], default);
        Assert.NotEqual(first.AccountId, second.AccountId);

        await resolver.ReportAsync(first.AccountId!, tenant, AccountOutcome.RateLimited, DateTimeOffset.UtcNow.AddHours(2), 1, default, first.PoolUsageId);
        var third = await resolver.ResolveAsync(user, ModelProviders.Codex, null, null, [], default);
        Assert.Equal(second.AccountId, third.AccountId);
        var exhausted = await resolver.ResolveAsync(user, ModelProviders.Codex, null, null, [second.AccountId!], default);
        Assert.Equal(CredentialSource.Unavailable, exhausted.Source);
        Assert.Equal(ModelAccountWaitCodes.PoolExhausted, exhausted.ReasonCode);
        Assert.Contains("own account", exhausted.Reason, StringComparison.OrdinalIgnoreCase);

        var own = await AddAsync(db, vault, ModelProviders.Codex, "mine", tenant, "usr_1");
        var chosen = await resolver.ResolveAsync(user, ModelProviders.Codex, null, null, [], default);
        Assert.Equal(CredentialSource.Own, chosen.Source);
        Assert.Equal(own.Id, chosen.AccountId);
        Assert.Equal("mine", chosen.Env["OPENAI_API_KEY"]);
        var other = await resolver.ResolveAsync(Subject.ForUser(tenant, "usr_2"), ModelProviders.Codex, null, null, [], default);
        Assert.Equal(CredentialSource.Pool, other.Source);
        Assert.NotEqual(a.Id + b.Id, own.Id);
    }

    [Fact]
    public async Task Pool_is_open_by_default_and_closed_by_block_or_quota()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.Gemini);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var user = Subject.ForUser(tenant, "usr_" + Guid.NewGuid().ToString("N"));
        Assert.Equal(ModelAccountWaitCodes.SubscriptionRequired, (await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default)).ReasonCode);
        await SubscribeAsync(db, user.Id);
        Assert.Equal(ModelAccountWaitCodes.PoolExhausted, (await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default)).ReasonCode);
        await AddAsync(db, vault, ModelProviders.Gemini, "g1");
        Assert.Equal(CredentialSource.Pool, (await resolver.ResolveAsync(user, ModelProviders.Gemini, null, "prj_1", [], default)).Source);

        db.PoolRules.Add(new PoolRule { Id = "prl_" + Guid.NewGuid().ToString("N"), TenantId = tenant, ProjectId = "prj_blocked", Blocked = true });
        await db.SaveChangesAsync();
        var blocked = await resolver.ResolveAsync(user, ModelProviders.Gemini, null, "prj_blocked", [], default);
        Assert.Equal(ModelAccountWaitCodes.PoolBlocked, blocked.ReasonCode);
        Assert.Equal(CredentialSource.Pool, (await resolver.ResolveAsync(user, ModelProviders.Gemini, null, "prj_ok", [], default)).Source);

        Assert.Equal(CredentialSource.Pool, (await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default)).Source);
    }

    [Fact]
    public async Task Subscription_message_points_to_subscribing_or_own_account_and_never_reaches_a_user_with_an_own_account()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.Gemini);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var user = Subject.ForUser(tenant, "usr_" + Guid.NewGuid().ToString("N"));
        var none = await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default);
        Assert.Equal(ModelAccountWaitCodes.SubscriptionRequired, none.ReasonCode);
        Assert.Contains("ya abunə olun", none.Reason, StringComparison.Ordinal);
        Assert.Contains("AI hesabları", none.Reason, StringComparison.Ordinal);

        var own = await AddAsync(db, vault, ModelProviders.Gemini, "mine", tenant, user.Id);
        Assert.Equal(CredentialSource.Own, (await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default)).Source);
        own.Status = ModelAccountStatuses.RateLimited;
        own.RateLimitedUntil = DateTimeOffset.UtcNow.AddHours(1);
        await db.SaveChangesAsync();
        var limited = await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default);
        Assert.NotEqual(ModelAccountWaitCodes.SubscriptionRequired, limited.ReasonCode);
        Assert.DoesNotContain("abunə", limited.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Observed_limits_are_stored_on_the_account_and_the_run_keeps_its_percent_delta()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.Gemini);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var user = Subject.ForUser(tenant, "usr_" + Guid.NewGuid().ToString("N"));
        await SubscribeAsync(db, user.Id);
        var account = await AddAsync(db, vault, ModelProviders.Gemini, "pool");
        var resets = DateTimeOffset.UtcNow.AddHours(3);
        await resolver.ObserveLimitsAsync(account.Id, tenant, new(new(10, resets), new(40, resets.AddDays(2))), default);

        var run = await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default, "tsk_p");
        await resolver.ObserveLimitsAsync(account.Id, tenant, new(new(14.5, resets), new(41, resets.AddDays(2))), default, run.PoolUsageId);

        var row = await db.Accounts.AsNoTracking().SingleAsync(x => x.Id == account.Id);
        Assert.Equal(14.5, row.FiveHourUsedPercent);
        Assert.Equal(41, row.WeeklyUsedPercent);
        Assert.NotNull(row.ObservedAt);
        var usage = await db.PoolUsage.AsNoTracking().SingleAsync(x => x.Id == run.PoolUsageId);
        Assert.Equal(4.5, usage.FiveHourDeltaPercent);
        Assert.Equal(1, usage.WeeklyDeltaPercent);
    }

    [Fact]
    public async Task Pool_waits_only_users_over_their_share_and_only_while_the_pool_is_busy()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.Gemini);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var heavy = Subject.ForUser(tenant, "usr_" + Guid.NewGuid().ToString("N"));
        var light = Subject.ForUser(tenant, "usr_" + Guid.NewGuid().ToString("N"));
        await SubscribeAsync(db, heavy.Id, five: 10);
        await SubscribeAsync(db, light.Id, five: 10);
        var account = await AddAsync(db, vault, ModelProviders.Gemini, "pool");
        var resets = DateTimeOffset.UtcNow.AddHours(3);

        // Pool at 50%: free capacity is borrowable even for a user over their 10% share.
        await resolver.ObserveLimitsAsync(account.Id, tenant, new(new(38, resets), new(5, resets.AddDays(2))), default);
        var run = await resolver.ResolveAsync(heavy, ModelProviders.Gemini, null, null, [], default, "tsk_h");
        await resolver.ObserveLimitsAsync(account.Id, tenant, new(new(50, resets), new(5, resets.AddDays(2))), default, run.PoolUsageId);
        Assert.Equal(12, (await db.PoolUsage.AsNoTracking().SingleAsync(x => x.Id == run.PoolUsageId)).FiveHourDeltaPercent);
        Assert.Equal(CredentialSource.Pool, (await resolver.ResolveAsync(heavy, ModelProviders.Gemini, null, null, [], default)).Source);

        // Pool at 75%: the heavy user waits until the window resets, the one inside their share does not.
        await resolver.ObserveLimitsAsync(account.Id, tenant, new(new(75, resets), new(5, resets.AddDays(2))), default);
        var waiting = await resolver.ResolveAsync(heavy, ModelProviders.Gemini, null, null, [], default);
        Assert.Equal(ModelAccountWaitCodes.PoolShareExceeded, waiting.ReasonCode);
        Assert.Contains("opens again", waiting.Reason, StringComparison.Ordinal);
        Assert.Equal(CredentialSource.Pool, (await resolver.ResolveAsync(light, ModelProviders.Gemini, null, null, [], default)).Source);

        // Once the window resets (pool back to 0) the heavy user runs again.
        await resolver.ObserveLimitsAsync(account.Id, tenant, new(new(1, DateTimeOffset.UtcNow.AddHours(5)), null), default);
        Assert.Equal(CredentialSource.Pool, (await resolver.ResolveAsync(heavy, ModelProviders.Gemini, null, null, [], default)).Source);
    }

    [Fact]
    public async Task Pool_picks_the_account_with_the_lowest_used_percent()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.Gemini);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var user = Subject.ForUser(tenant, "usr_" + Guid.NewGuid().ToString("N"));
        await SubscribeAsync(db, user.Id);
        var busy = await AddAsync(db, vault, ModelProviders.Gemini, "busy");
        var calm = await AddAsync(db, vault, ModelProviders.Gemini, "calm");
        var resets = DateTimeOffset.UtcNow.AddHours(3);
        await resolver.ObserveLimitsAsync(busy.Id, tenant, new(new(60, resets), new(10, resets.AddDays(2))), default);
        await resolver.ObserveLimitsAsync(calm.Id, tenant, new(new(5, resets), new(10, resets.AddDays(2))), default);
        Assert.Equal(calm.Id, (await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default)).AccountId);
    }

    [Fact]
    public async Task A_task_can_rotate_and_attempt_minutes_are_reported_once()
    {
        var (scope, db, resolver, vault) = await OpenAsync(ModelProviders.Gemini);
        using var _ = scope;
        var tenant = "ten_" + Guid.NewGuid().ToString("N");
        var user = Subject.ForUser(tenant, "usr_1");
        await SubscribeAsync(db, user.Id);
        await AddAsync(db, vault, ModelProviders.Gemini, "first");
        await AddAsync(db, vault, ModelProviders.Gemini, "second");

        var first = await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [], default, "tsk_first");
        await resolver.ReportAsync(first.AccountId!, tenant, AccountOutcome.RateLimited, null, 2, default, first.PoolUsageId);
        var rotated = await resolver.ResolveAsync(user, ModelProviders.Gemini, null, null, [first.AccountId!], default, "tsk_first");
        Assert.Equal(CredentialSource.Pool, rotated.Source);
        await resolver.ReportAsync(rotated.AccountId!, tenant, AccountOutcome.Ok, null, 3, default, rotated.PoolUsageId);
        await resolver.ReportAsync(rotated.AccountId!, tenant, AccountOutcome.Ok, null, 3, default, rotated.PoolUsageId);

        Assert.Equal(5.0, await db.PoolUsage.Where(x => x.TenantId == tenant).SumAsync(x => x.Minutes));
    }

    [Fact]
    public async Task Admin_endpoints_are_for_platform_admins_only_and_never_return_credentials()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var denied = await workspace.Owner.CallAsync(HttpMethod.Get, Admin, null, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await workspace.Owner.CallAsync(HttpMethod.Post, Admin, new { provider = "gemini", credential = "x" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await workspace.Owner.GetAsync(Admin + "/settings")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await workspace.Owner.CallAsync(HttpMethod.Put, Admin + "/rules", new { tenant_id = workspace.TenantId, blocked = true })).Status);

        var admin = new TestUser(factory, AiHubApiFactory.PlatformAdminSubject);
        var secret = "pool-secret-" + Guid.NewGuid().ToString("N");
        var created = await admin.CallAsync(HttpMethod.Post, Admin, new { provider = "anthropic", label = "Team key", credential = secret });
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal("system", created.Body.GetProperty("owner").GetString());
        Assert.Equal("api_key", created.Body.GetProperty("auth_kind").GetString());
        Assert.True(created.Body.GetProperty("credential_set").GetBoolean());
        var id = created.Body.GetProperty("id").GetString()!;
        var listed = await admin.GetAsync(Admin);
        Assert.DoesNotContain(secret, listed.Body.GetRawText(), StringComparison.Ordinal);

        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var row = await scope.ServiceProvider.GetRequiredService<ModelsDbContext>().Accounts.SingleAsync(x => x.Id == id);
            Assert.DoesNotContain(secret, row.ProtectedCredential, StringComparison.Ordinal);
            Assert.Equal(secret, scope.ServiceProvider.GetRequiredService<CredentialVault>().Unprotect(row));
        }

        var disabled = await admin.CallAsync(HttpMethod.Patch, $"{Admin}/{id}", new { status = "disabled" });
        Assert.Equal("disabled", disabled.Body.GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.CallAsync(HttpMethod.Patch, $"{Admin}/{id}", new { status = "expired" })).Status);

        var rule = await admin.CallAsync(HttpMethod.Put, Admin + "/rules", new { tenant_id = workspace.TenantId, blocked = true });
        Assert.Equal(HttpStatusCode.OK, rule.Status);
        var status = await workspace.Owner.GetAsync("/api/v1/model-accounts/pool-status", workspace.TenantId);
        Assert.False(status.Body.GetProperty("available").GetBoolean());
        Assert.Equal("pool_blocked", status.Body.GetProperty("reason_code").GetString());
        Assert.Equal(HttpStatusCode.NoContent, (await admin.CallAsync(HttpMethod.Delete, $"{Admin}/rules/{rule.Body.GetProperty("id").GetString()}")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.CallAsync(HttpMethod.Delete, $"{Admin}/{id}")).Status);

        await using var audit = factory.Services.CreateAsyncScope();
        var source = audit.ServiceProvider.GetRequiredService<Npgsql.NpgsqlDataSource>();
        await using var command = source.CreateCommand("select count(*) from tenancy.platform_audit_log where user_id = $1 and action like 'models.pool.%'");
        command.Parameters.AddWithValue(AiHubApiFactory.PlatformAdminSubject);
        Assert.True((long)(await command.ExecuteScalarAsync())! >= 5);
    }

    [Fact]
    public async Task Subscription_admin_is_platform_only_and_a_user_sees_their_plan()
    {
        var workspace = await Workspace.CreateAsync(factory);
        Assert.Equal(HttpStatusCode.Forbidden, (await workspace.Owner.GetAsync("/api/v1/admin/subscription-plans")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/admin/subscription-plans", new { name = "x", engines = new[] { "gemini" } })).Status);
        var mine = await workspace.Owner.GetAsync("/api/v1/me/subscription");
        Assert.Equal(HttpStatusCode.OK, mine.Status);
        Assert.Equal(JsonValueKind.Null, mine.Body.GetProperty("plan").ValueKind);
    }

    [Fact]
    public async Task Members_manage_only_their_own_accounts_and_pool_credentials_stay_hidden()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var member = await workspace.AddMemberAsync(BuiltInRoles.Member);
        var created = await member.CallAsync(HttpMethod.Post, "/api/v1/model-accounts",
            new { provider = "codex", label = "My codex", credential = "{\"tokens\":{\"access_token\":\"x\"}}" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal("auth_file", created.Body.GetProperty("auth_kind").GetString());
        var id = created.Body.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Forbidden, (await workspace.Owner.CallAsync(HttpMethod.Delete, $"/api/v1/model-accounts/{id}", null, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await member.CallAsync(HttpMethod.Delete, $"/api/v1/model-accounts/{id}", null, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await member.CallAsync(HttpMethod.Post, "/api/v1/model-accounts",
            new { provider = "gemini", auth_kind = "oauth_token", credential = "x" }, workspace.TenantId)).Status);
    }

    [Fact]
    public async Task Login_is_unavailable_unless_enabled_and_gemini_has_no_login()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var gemini = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/model-account-logins", new { provider = "gemini" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, gemini.Status);
        var codex = await workspace.Owner.CallAsync(HttpMethod.Post, "/api/v1/model-account-logins", new { provider = "codex" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, codex.Status);
    }
}

public sealed class LoginOutputTests
{
    [Fact]
    public void Parses_codex_device_code_and_claude_oauth_link()
    {
        const string Codex = "\n1. Open this link\n   \u001b[94mhttps://auth.openai.com/codex/device\u001b[0m\n\n2. Enter this one-time code \u001b[90m(expires in 15 minutes)\u001b[0m\n   \u001b[94m45LZ-X0NK7\u001b[0m\n";
        Assert.Equal("https://auth.openai.com/codex/device", Features.ModelAccountLogins.LoginOutput.FindUrl(Codex));
        Assert.Equal("45LZ-X0NK7", Features.ModelAccountLogins.LoginOutput.FindDeviceCode(Codex));
        const string Claude = "\u001b]8;id=1;https://claude.com/cai/oauth/authorize?code=true&state=abc\u0007shown\u001b]8;;\u0007\r\nYour OAuth token: sk-ant-oat01-AbCdEfGhIjKlMnOpQrStUvWxYz0123456789_-\r\n";
        Assert.Equal("https://claude.com/cai/oauth/authorize?code=true&state=abc", Features.ModelAccountLogins.LoginOutput.FindUrl(Claude));
        Assert.StartsWith("sk-ant-oat01-AbCd", Features.ModelAccountLogins.LoginOutput.FindClaudeToken(Claude), StringComparison.Ordinal);
    }
}
