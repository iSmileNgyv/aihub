using Iso.Access;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Features.CreateModelAccount;
using AiHub.Modules.Models.Persistence;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Models.Features.AdminAgentAccounts;

/// <summary>Platform-admin only endpoints for the shared agent pool. Not tenant scoped; every call is written to the platform audit log.</summary>
internal sealed class AdminAgentAccountsEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        const string Tag = "Agent account pool";
        routes.MapGet(ModelAccountRoutes.AdminCollection, (AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.ListAsync(http, ct))
            .RequireAuthenticatedOnly().WithName("getAdminAgentAccounts").WithTags(Tag);
        routes.MapPost(ModelAccountRoutes.AdminCollection, (AdminAccountInput input, AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.CreateAsync(input, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("postAdminAgentAccounts").WithTags(Tag);
        routes.MapPatch(ModelAccountRoutes.AdminCollection + "/{account_id}", (string account_id, AdminAccountPatch patch, AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.PatchAsync(account_id, patch, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("patchAdminAgentAccounts").WithTags(Tag);
        routes.MapDelete(ModelAccountRoutes.AdminCollection + "/{account_id}", (string account_id, AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.DeleteAsync(account_id, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("deleteAdminAgentAccounts").WithTags(Tag);
        routes.MapGet(ModelAccountRoutes.AdminSettings, (AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.GetSettingsAsync(http, ct))
            .RequireAuthenticatedOnly().WithName("getAdminAgentAccountSettings").WithTags(Tag);
        routes.MapPut(ModelAccountRoutes.AdminSettings, (SettingsInput input, AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.PutSettingsAsync(input, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("putAdminAgentAccountSettings").WithTags(Tag);
        routes.MapPut(ModelAccountRoutes.AdminRules, (RuleInput input, AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.PutRuleAsync(input, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("putAdminAgentAccountRules").WithTags(Tag);
        routes.MapDelete(ModelAccountRoutes.AdminRules + "/{rule_id}", (string rule_id, AdminAgentAccountsHandler h, HttpContext http, CancellationToken ct) => h.DeleteRuleAsync(rule_id, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("deleteAdminAgentAccountRules").WithTags(Tag);
    }
}

internal sealed class AdminAccountInput
{
    public string? Provider { get; init; }
    public string? Label { get; init; }
    public string? AuthKind { get; init; }
    public string? Credential { get; init; }
}

internal sealed class AdminAccountPatch
{
    public string? Label { get; init; }

    /// <summary><c>active</c> or <c>disabled</c>.</summary>
    public string? Status { get; init; }
}

internal sealed class RuleInput
{
    public string? TenantId { get; init; }
    public string? ProjectId { get; init; }
    public bool Blocked { get; init; }
}

internal sealed record RuleResponse(string Id, string TenantId, string? ProjectId, bool Blocked);

internal sealed record TenantUsageResponse(string TenantId, int TasksToday, int TasksMonth, double MinutesToday, double MinutesMonth);

internal sealed record AdminSettingsResponse(RuleResponse[] Rules, TenantUsageResponse[] Usage, double FairShareThresholdPercent);

internal sealed class SettingsInput
{
    public double? FairShareThresholdPercent { get; init; }
}

internal sealed class AdminAgentAccountsHandler(
    ModelsDbContext db, ICurrentUser user, IPlatformAuditLog audit, IModelEngineFactory engines, IPrefixedIdGenerator ids,
    CredentialVault vault, TimeProvider clock)
{
    private const string Prefix = "models.pool.";

    public async Task<IResult> ListAsync(HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "list", null, ct);
        var rows = await db.Accounts.Where(x => x.TenantId == null).OrderBy(x => x.Provider).ThenBy(x => x.CreatedAt).ToListAsync(ct);
        return TypedResults.Ok(rows.Select(x => ModelAccountResponse.From(x, null, clock)).ToArray());
    }

    public async Task<IResult> CreateAsync(AdminAccountInput input, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "create", null, ct);
        var errors = new Dictionary<string, string[]>();
        if (engines.Resolve(input.Provider) is null)
        {
            errors["provider"] = ["Choose a supported provider."];
        }

        if (string.IsNullOrWhiteSpace(input.Credential))
        {
            errors["credential"] = ["Credential is required."];
        }
        else if (errors.Count == 0)
        {
            var kind = AccountKinds.Resolve(input.Provider, input.AuthKind, input.Credential);
            if (!ModelAuthKinds.All.Contains(kind) || !AccountKinds.Allowed(input.Provider, kind))
            {
                errors["auth_kind"] = ["This engine does not support that credential type."];
            }
            else if (kind == ModelAuthKinds.AuthFile && !AccountKinds.ValidAuthFile(input.Credential))
            {
                errors["credential"] = ["auth.json must be a JSON object with tokens."];
            }
        }

        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }

        var account = await CreateModelAccountHandler.BuildAsync(engines, ids, vault, null, user.UserId, input.Provider!, input.Label, input.AuthKind, input.Credential!, clock, ct);
        db.Accounts.Add(account);
        await db.SaveChangesAsync(ct);
        return TypedResults.Created((string?)null, ModelAccountResponse.From(account, null, clock));
    }

    public async Task<IResult> PatchAsync(string accountId, AdminAccountPatch patch, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "update", accountId, ct);
        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId && x.TenantId == null, ct) ?? throw Problems.NotFound("Account not found");
        if (patch.Status is not (null or ModelAccountStatuses.Active or ModelAccountStatuses.Disabled))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["status"] = ["Use active or disabled."] });
        }

        if (!string.IsNullOrWhiteSpace(patch.Label))
        {
            account.Label = patch.Label.Trim();
        }

        if (patch.Status is { } status)
        {
            account.Status = status;
            account.RateLimitedUntil = null;
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.Ok(ModelAccountResponse.From(account, null, clock));
    }

    public async Task<IResult> DeleteAsync(string accountId, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "delete", accountId, ct);
        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        var account = await db.Accounts.SingleOrDefaultAsync(x => x.Id == accountId && x.TenantId == null, ct) ?? throw Problems.NotFound("Account not found");
        db.Accounts.Remove(account);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    public async Task<IResult> GetSettingsAsync(HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "settings.read", null, ct);
        var rules = await db.PoolRules.OrderBy(x => x.TenantId).ThenBy(x => x.ProjectId).ToListAsync(ct);
        var now = clock.GetUtcNow();
        var day = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
        var month = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var usage = (await db.PoolUsage.Where(x => x.At >= month).Select(x => new { x.TenantId, x.At, x.Minutes, x.TaskId, x.Id }).ToListAsync(ct))
            .GroupBy(x => x.TenantId)
            .Select(g => new TenantUsageResponse(g.Key, g.Where(x => x.At >= day).Select(x => x.TaskId ?? x.Id).Distinct().Count(), g.Select(x => x.TaskId ?? x.Id).Distinct().Count(), g.Where(x => x.At >= day).Sum(x => x.Minutes), g.Sum(x => x.Minutes)))
            .OrderBy(x => x.TenantId, StringComparer.Ordinal).ToArray();
        return TypedResults.Ok(new AdminSettingsResponse([.. rules.Select(ToResponse)], usage, await FairShare.ThresholdAsync(db, ct)));
    }

    public async Task<IResult> PutSettingsAsync(SettingsInput input, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "settings.update", null, ct);
        if (input.FairShareThresholdPercent is not { } threshold || !double.IsFinite(threshold) || threshold is < 1 or > 100)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["fair_share_threshold_percent"] = ["Enter a percent between 1 and 100."] });
        }

        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        var settings = await db.PoolSettings.SingleOrDefaultAsync(ct);
        if (settings is null)
        {
            settings = new PoolSettings();
            db.PoolSettings.Add(settings);
        }

        settings.FairShareThresholdPercent = threshold;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.Ok(new { fair_share_threshold_percent = threshold });
    }

    public async Task<IResult> PutRuleAsync(RuleInput input, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "rule.update", input.TenantId, ct);
        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        if (string.IsNullOrWhiteSpace(input.TenantId))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["tenant_id"] = ["Tenant is required."] });
        }

        var projectId = string.IsNullOrWhiteSpace(input.ProjectId) ? null : input.ProjectId;
        var rule = await db.PoolRules.SingleOrDefaultAsync(x => x.TenantId == input.TenantId && x.ProjectId == projectId, ct);
        if (rule is null)
        {
            rule = new PoolRule { Id = ids.Create("prl"), TenantId = input.TenantId, ProjectId = projectId };
            db.PoolRules.Add(rule);
        }

        rule.Blocked = input.Blocked;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.Ok(ToResponse(rule));
    }

    public async Task<IResult> DeleteRuleAsync(string ruleId, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "rule.delete", ruleId, ct);
        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        var rule = await db.PoolRules.SingleOrDefaultAsync(x => x.Id == ruleId, ct) ?? throw Problems.NotFound("Rule not found");
        db.PoolRules.Remove(rule);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    private static RuleResponse ToResponse(PoolRule x) => new(x.Id, x.TenantId, x.ProjectId, x.Blocked);

    private async Task GuardAsync(HttpContext http, string action, string? resource, CancellationToken ct)
    {
        if (!user.IsPlatformAdmin)
        {
            throw Problems.Forbidden("Forbidden", "The agent account pool is for platform admins.");
        }

        if (action is not ("list" or "settings.read"))
        {
            await EndpointAuthorizationExtensions.RequireStepUpAsync(http, string.Empty, user.UserId, ModelPermissions.ManagePool);
        }

        await AuditAsync(http, action, resource, ct);
    }

    private Task AuditAsync(HttpContext http, string action, string? resource, CancellationToken ct) =>
        audit.RecordAsync(new PlatformAuditEntry(user.UserId, null, Prefix + action, resource, http.Request.Method, http.Request.Path,
            System.Diagnostics.Activity.Current?.TraceId.ToString()), ct);
}
