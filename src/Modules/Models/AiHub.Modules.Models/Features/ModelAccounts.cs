using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using static AiHub.Modules.Models.Contracts.ModelAccountWaitCodes;

namespace AiHub.Modules.Models.Features;

internal static class ModelAccountRoutes
{
    public const string Collection = "/model-accounts";
    public const string Item = "/model-accounts/{account_id}";
    public const string Logins = "/model-account-logins";
    public const string PoolStatus = "/model-accounts/pool-status";
    public const string AdminCollection = "/admin/agent-accounts";
    public const string AdminRules = "/admin/agent-accounts/rules";
    public const string AdminSettings = "/admin/agent-accounts/settings";
}

/// <summary>Account metadata. The credential is never part of any response; <c>credential_set</c> only says one is stored.</summary>
internal sealed record ModelAccountResponse(
    string Id, string Provider, string Label, string Owner, string Status, string AuthKind, bool Own, bool CredentialSet,
    DateTimeOffset? RateLimitedUntil, DateTimeOffset? LastUsedAt, long UseCount, double MinutesUsed, DateTimeOffset CreatedAt,
    double? FiveHourUsedPercent = null, DateTimeOffset? FiveHourResetsAt = null, double? WeeklyUsedPercent = null, DateTimeOffset? WeeklyResetsAt = null,
    DateTimeOffset? ObservedAt = null)
{
    public const string TenantOwner = "tenant";
    public const string SystemOwner = "system";

    public static ModelAccountResponse From(ModelAccount account, string? viewerUserId = null, TimeProvider? clock = null)
    {
        var status = account.Status;
        if (status == ModelAccountStatuses.RateLimited && account.RateLimitedUntil is { } until && clock is not null && until <= clock.GetUtcNow())
        {
            status = ModelAccountStatuses.Active;
        }

        return new(account.Id, account.Provider, account.Label, account.IsSystem ? SystemOwner : TenantOwner, status, account.AuthKind,
            viewerUserId is not null && account.OwnerUserId == viewerUserId, !string.IsNullOrEmpty(account.ProtectedCredential),
            account.RateLimitedUntil, account.LastUsedAt, account.UseCount, account.MinutesUsed, account.CreatedAt,
            account.FiveHourUsedPercent, account.FiveHourResetsAt, account.WeeklyUsedPercent, account.WeeklyResetsAt, account.ObservedAt);
    }
}

internal sealed class ModelOptions
{
    public const string SectionName = "Models";
    public const string KeyRingPathKey = SectionName + ":KeyRingPath";
    public bool AllowAmbientCredentials { get; set; }
    public const string LocalLoginKey = SectionName + ":LocalLogin:Enabled";
}

/// <summary>Encrypts account credentials with ASP.NET Core Data Protection (the platform master key ring).</summary>
internal sealed class CredentialVault(IDataProtectionProvider protection)
{
    internal const string Purpose = "AiHub.Models.ModelAccountCredential.v1";
    private const string SystemScope = "system";

    public string Protect(string? tenantId, string accountId, string credential) =>
        protection.CreateProtector(Purpose, tenantId ?? SystemScope, accountId).Protect(credential);

    public string Unprotect(ModelAccount account) =>
        protection.CreateProtector(Purpose, account.TenantId ?? SystemScope, account.Id).Unprotect(account.ProtectedCredential);
}

/// <summary>Pure account selection and credential-to-environment mapping.</summary>
internal static class AccountSelection
{
    private const string ClaudeOauthPrefix = "sk-ant-oat";
    public const string CodexAuthJsonEnv = "AIHUB_CODEX_AUTH_JSON";

    public static bool Selectable(ModelAccount account, DateTimeOffset now) => account.Status switch
    {
        ModelAccountStatuses.Active => true,
        ModelAccountStatuses.RateLimited => account.RateLimitedUntil is { } until && until <= now,
        _ => false,
    };

    /// <summary>Least recently used selectable account; never-used accounts first.</summary>
    public static ModelAccount? Pick(IEnumerable<ModelAccount> accounts, string provider, DateTimeOffset now, IReadOnlyCollection<string> excluded) =>
        accounts.Where(x => x.Provider == provider && !excluded.Contains(x.Id) && Selectable(x, now))
            .OrderBy(x => x.LastUsedAt ?? DateTimeOffset.MinValue).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id, StringComparer.Ordinal)
            .FirstOrDefault();

    /// <summary>False for a blank credential or a Claude token the CLI rejects as "Not logged in" (not an access token, or with line breaks).</summary>
    public static bool UsableCredential(ModelAccount account, string credential)
    {
        if (string.IsNullOrWhiteSpace(credential))
        {
            return false;
        }

        if (account.Provider == ModelProviders.ClaudeCode && account.AuthKind == ModelAuthKinds.OAuthToken)
        {
            return ClaudeTokenShape(credential);
        }

        return true;
    }

    public static bool ClaudeTokenShape(string credential) =>
        credential.Trim() is var token && token.StartsWith(ClaudeOauthPrefix, StringComparison.Ordinal) && !token.Any(char.IsWhiteSpace);

    public static Dictionary<string, string> Env(ModelAccount account, string credential)
    {
        var name = (account.Provider, account.AuthKind) switch
        {
            (ModelProviders.ClaudeCode, ModelAuthKinds.OAuthToken) => "CLAUDE_CODE_OAUTH_TOKEN",
            (ModelProviders.ClaudeCode, _) => credential.StartsWith(ClaudeOauthPrefix, StringComparison.Ordinal) ? "CLAUDE_CODE_OAUTH_TOKEN" : "ANTHROPIC_API_KEY",
            (ModelProviders.Codex, ModelAuthKinds.AuthFile) => CodexAuthJsonEnv,
            (ModelProviders.Codex or ModelProviders.OpenAi, _) => "OPENAI_API_KEY",
            (ModelProviders.Gemini or ModelProviders.Google, _) => "GEMINI_API_KEY",
            _ => "ANTHROPIC_API_KEY",
        };
        return new() { [name] = credential };
    }
}

internal sealed class ModelAccountAccess(ModelsDbContext db, IAuthorizer authorizer) : IModelAccountAccess
{
    public async Task<bool> CanUseAsync(Subject caller, string accountId, string provider, CancellationToken ct)
    {
        var resource = new ResourceRef(ModelPermissions.AccountResource, accountId);
        if (!await authorizer.CanAsync(caller, ModelPermissions.Use, resource, ct))
        {
            return false;
        }

        return await db.Accounts.AnyAsync(x => x.Id == accountId && x.Provider == provider
            && (x.TenantId == null || x.TenantId == caller.TenantId), ct);
    }
}

internal sealed class ModelAccountCatalog(ModelsDbContext db) : IModelAccountCatalog
{
    public async Task<IReadOnlyList<ModelAccountRef>> ListTenantAccountsAsync(string? tenantId, CancellationToken ct) =>
        await db.Accounts.AsNoTracking()
            .Where(x => x.TenantId != null && (tenantId == null || x.TenantId == tenantId) && x.Status != ModelAccountStatuses.Disabled)
            .OrderBy(x => x.CreatedAt).ThenBy(x => x.Id)
            .Select(x => new ModelAccountRef(x.TenantId!, x.Id, x.Provider, x.OwnerUserId)).ToListAsync(ct);
}

internal sealed class AsyncDisposeLast(Func<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> current) : IAsyncDisposable
{
    public ValueTask DisposeAsync() => current().DisposeAsync();
}

internal sealed class ModelCredentialResolver(ModelsDbContext db, CredentialVault vault, TimeProvider clock, IPrefixedIdGenerator ids, IOptions<ModelOptions> options)
    : IModelCredentialResolver
{
    public async Task<CredentialResolution> ResolveAsync(
        Subject caller, string provider, string? accountId, string? projectId, IReadOnlyCollection<string> excluded, CancellationToken ct, string? taskId = null)
    {
        var transaction = await db.LockAccountAdmissionAsync(ct);
        await using var _ = new AsyncDisposeLast(() => transaction);
        // Rotation can resolve again in the same scope after a different worker used an account.
        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var tenantId = caller.TenantId;
        var mine = await db.Accounts.Where(x => x.TenantId == tenantId && x.Provider == provider).ToListAsync(ct);

        var explicitAccount = accountId is null ? null : mine.SingleOrDefault(x => x.Id == accountId);
        var usableExplicit = explicitAccount is not null && !excluded.Contains(explicitAccount.Id) && AccountSelection.Selectable(explicitAccount, now)
            ? explicitAccount : null;
        var unusable = new List<string>(excluded);
        ModelAccount? own = null;
        Dictionary<string, string>? env = null;
        while (true)
        {
            own = (usableExplicit is not null && !unusable.Contains(usableExplicit.Id) && usableExplicit.OwnerUserId == caller.Id ? usableExplicit : null)
                ?? AccountSelection.Pick(mine.Where(x => x.OwnerUserId == caller.Id), provider, now, unusable)
                ?? (usableExplicit is not null && !unusable.Contains(usableExplicit.Id) ? usableExplicit : null)
                ?? AccountSelection.Pick(mine.Where(x => x.OwnerUserId is null), provider, now, unusable);
            if (own is null)
            {
                break;
            }

            var credential = vault.Unprotect(own);
            if (AccountSelection.UsableCredential(own, credential))
            {
                env = AccountSelection.Env(own, credential);
                break;
            }

            // A stored credential the CLI cannot use ("Not logged in"): mark it so the user reconnects instead of failing every run.
            own.Status = ModelAccountStatuses.Expired;
            own.RateLimitedUntil = null;
            unusable.Add(own.Id);
            own = null;
        }

        if (own is not null && env is not null)
        {
            MarkUsed(own, now);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new(CredentialSource.Own, own.Id, env);
        }

        if (unusable.Count > excluded.Count)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await transaction.DisposeAsync();
            transaction = await db.LockAccountAdmissionAsync(ct);
        }

        var pool = await db.Accounts.Where(x => x.TenantId == null && x.Provider == provider).ToListAsync(ct);
        if (pool.Count == 0 && mine.Count > 0)
        {
            return CredentialResolution.None(AccountUnusable, $"Your {provider} account \"{string.Join("\", \"", mine.Select(x => x.Label))}\" is expired, rejected or has an invalid credential. Reconnect it in Settings > AI accounts.");
        }

        if (pool.Count == 0 && options.Value.AllowAmbientCredentials && !await PoolBlockedAsync(tenantId, projectId, ct))
        {
            return CredentialResolution.Ambient;
        }

        var (plan, denied) = await PoolAccessAsync(caller, projectId, now, ct);
        if (denied is { } denial)
        {
            // Someone with an own account of this engine is never told to subscribe or add an account: say why that account cannot run.
            if (denial.Code == SubscriptionRequired && mine.Any(x => x.OwnerUserId == caller.Id))
            {
                var when = mine.Where(x => x.OwnerUserId == caller.Id && x.Status == ModelAccountStatuses.RateLimited && x.RateLimitedUntil > now)
                    .Select(x => x.RateLimitedUntil).Min();
                return CredentialResolution.None(AccountUnusable, when is null
                    ? $"Your {provider} account is not available right now. Check it in Settings > AI accounts."
                    : $"Your {provider} account is rate limited until {when:u}.");
            }

            return CredentialResolution.None(denial.Code, denial.Reason);
        }

        if (!plan!.Engines.Contains(provider, StringComparer.Ordinal))
        {
            return CredentialResolution.None(EngineNotIncluded, EngineMessage);
        }

        if (pool.Count == 0)
        {
            return CredentialResolution.None(PoolExhausted, "No shared account is configured for this agent. Connect your own account to continue.");
        }

        var chosen = FairShare.PickLeastUsed(pool, provider, now, excluded);
        if (chosen is null)
        {
            var next = pool.Where(x => x.Status == ModelAccountStatuses.RateLimited && x.RateLimitedUntil > now).Select(x => x.RateLimitedUntil).Min();
            var when = next is null ? string.Empty : $" The first one is available again at {next:u}.";
            return CredentialResolution.None(PoolExhausted, "All shared agent accounts are rate limited or unavailable." + when + " Connect your own account to continue now.");
        }

        if (await ShareExceededAsync(caller.Id, plan, provider, pool, now, ct) is { } over)
        {
            return CredentialResolution.None(PoolShareExceeded, over);
        }

        var chosenEnv = AccountSelection.Env(chosen, vault.Unprotect(chosen));
        MarkUsed(chosen, now);
        var usageId = ids.Create("pus");
        db.PoolUsage.Add(new()
        {
            Id = usageId, TenantId = tenantId, UserId = caller.Id, ProjectId = projectId, AccountId = chosen.Id, TaskId = taskId, At = now,
            FiveHourStartPercent = OpenPercent(chosen.FiveHourUsedPercent, chosen.FiveHourResetsAt, now),
            WeeklyStartPercent = OpenPercent(chosen.WeeklyUsedPercent, chosen.WeeklyResetsAt, now),
        });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new(CredentialSource.Pool, chosen.Id, chosenEnv, PoolUsageId: usageId);
    }

    public async Task ReportAsync(string accountId, string tenantId, AccountOutcome outcome, DateTimeOffset? resetsAt, double minutes, CancellationToken ct, string? poolUsageId = null)
    {
        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        db.ChangeTracker.Clear();
        var usage = poolUsageId is null ? null : await db.PoolUsage.SingleOrDefaultAsync(
            x => x.Id == poolUsageId && x.AccountId == accountId && x.TenantId == tenantId, ct);
        if (usage?.Finished == true)
        {
            return;
        }

        if (usage is not null)
        {
            usage.Minutes = Math.Max(0, minutes);
            usage.Finished = true;
        }

        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId && (x.TenantId == null || x.TenantId == tenantId), ct);
        if (account is not null)
        {
            account.MinutesUsed += Math.Max(0, minutes);
            if (account.Status != ModelAccountStatuses.Disabled)
            {
                switch (outcome)
                {
                    case AccountOutcome.RateLimited:
                        account.Status = ModelAccountStatuses.RateLimited;
                        account.RateLimitedUntil = resetsAt ?? clock.GetUtcNow().AddHours(1);
                        break;
                    case AccountOutcome.Expired:
                        account.Status = ModelAccountStatuses.Expired;
                        account.RateLimitedUntil = null;
                        break;
                }
            }
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private static void MarkUsed(ModelAccount account, DateTimeOffset now)
    {
        account.LastUsedAt = now;
        account.UseCount++;
        if (account.Status == ModelAccountStatuses.RateLimited)
        {
            account.Status = ModelAccountStatuses.Active;
            account.RateLimitedUntil = null;
        }
    }

    private const string SubscriptionMessage = "AI işlətmək üçün ya abunə olun, ya da Tənzimləmələr → AI hesabları bölməsində öz AI hesabınızı əlavə edin.";
    private const string BlockedMessage = "The shared agent pool is not available for this workspace. Connect your own account.";
    private const string EngineMessage = "Your subscription does not include this engine. Connect your own account.";

    private Task<bool> PoolBlockedAsync(string tenantId, string? projectId, CancellationToken ct) =>
        db.PoolRules.AnyAsync(x => x.Blocked && x.TenantId == tenantId && (x.ProjectId == null || x.ProjectId == projectId), ct);

    private Task<SubscriptionPlan?> ActivePlanAsync(string userId, DateTimeOffset now, CancellationToken ct) =>
        db.UserSubscriptions.Where(x => x.UserId == userId && x.ExpiresAt > now)
            .Select(x => x.Plan).SingleOrDefaultAsync(ct);

    public async Task<(SubscriptionPlan? Plan, (string Code, string Reason)? Denied)> PoolAccessAsync(
        Subject caller, string? projectId, DateTimeOffset now, CancellationToken ct)
    {
        if (await PoolBlockedAsync(caller.TenantId, projectId, ct))
        {
            return (null, (PoolBlocked, BlockedMessage));
        }

        var plan = await ActivePlanAsync(caller.Id, now, ct);
        return plan is null ? (null, (SubscriptionRequired, SubscriptionMessage)) : (plan, null);
    }

    /// <summary>A message when the user is over their plan share and the pool is busy (null otherwise).</summary>
    private async Task<string?> ShareExceededAsync(string userId, SubscriptionPlan plan, string provider, List<ModelAccount> pool, DateTimeOffset now, CancellationToken ct)
    {
        var usage = await FairShare.UsageAsync(db, [userId], now, ct);
        var share = FairShare.Compute(provider, pool, usage, now);
        var threshold = await FairShare.ThresholdAsync(db, ct);
        if (FairShare.Exceeded(share, plan, threshold) is not { } wait)
        {
            return null;
        }

        var label = wait.Window == "five_hour" ? "5-hour" : "weekly";
        var when = wait.OpensAt is { } at ? $" It opens again at {at:u}." : string.Empty;
        return $"You used your share of the {label} {provider} limit and the shared pool is busy right now.{when} Connect your own account to continue now.";
    }

    public async Task ObserveLimitsAsync(string accountId, string tenantId, AccountLimits limits, CancellationToken ct, string? poolUsageId = null)
    {
        if (limits.FiveHour is null && limits.Weekly is null)
        {
            return;
        }

        db.ChangeTracker.Clear();
        var now = clock.GetUtcNow();
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId && (x.TenantId == null || x.TenantId == tenantId), ct);
        if (account is null)
        {
            return;
        }

        if (limits.FiveHour is { } five)
        {
            account.FiveHourUsedPercent = Math.Clamp(five.UsedPercent, 0, 100);
            account.FiveHourResetsAt = five.ResetsAt;
        }

        if (limits.Weekly is { } week)
        {
            account.WeeklyUsedPercent = Math.Clamp(week.UsedPercent, 0, 100);
            account.WeeklyResetsAt = week.ResetsAt;
        }

        account.ObservedAt = now;
        var usage = poolUsageId is null ? null : await db.PoolUsage.SingleOrDefaultAsync(
            x => x.Id == poolUsageId && x.AccountId == accountId && x.TenantId == tenantId, ct);
        if (usage is not null)
        {
            usage.FiveHourDeltaPercent = Delta(usage.FiveHourStartPercent, account.FiveHourUsedPercent) ?? usage.FiveHourDeltaPercent;
            usage.WeeklyDeltaPercent = Delta(usage.WeeklyStartPercent, account.WeeklyUsedPercent) ?? usage.WeeklyDeltaPercent;
        }

        await db.SaveChangesAsync(ct);
    }

    /// <summary>Percentage points consumed since the run started; a window that reset meanwhile restarts from zero.</summary>
    private static double? Delta(double? start, double? current) =>
        start is { } from && current is { } now ? Math.Round(now >= from ? now - from : now, 2) : null;

    /// <summary>Percent still counting against the window at <paramref name="now"/> (0 once it reset); null if never observed.</summary>
    private static double? OpenPercent(double? percent, DateTimeOffset? resetsAt, DateTimeOffset now) =>
        percent is null ? null : resetsAt > now ? percent : 0;
}
