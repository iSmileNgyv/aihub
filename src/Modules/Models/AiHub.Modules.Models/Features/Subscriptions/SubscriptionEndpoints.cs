using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Persistence;
using AiHub.Modules.Tenancy.Contracts;
using Iso.Access;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Models.Features.Subscriptions;

internal sealed class SubscriptionEndpoints : IEndpoint
{
    private const string Plans = "/admin/subscription-plans";
    private const string Plan = Plans + "/{plan_id}";
    private const string Users = "/admin/user-subscriptions";
    private const string User = Users + "/{user_id}";

    public void Map(IEndpointRouteBuilder routes)
    {
        const string Tag = "Subscriptions";
        routes.MapGet("/me/subscription", (SubscriptionHandler h, CancellationToken ct) => h.MineAsync(ct))
            .RequireAuthenticatedOnly().WithName("getMySubscription").WithTags(Tag);
        routes.MapGet(Plans, (SubscriptionHandler h, HttpContext http, CancellationToken ct) => h.PlansAsync(http, ct))
            .RequireAuthenticatedOnly().WithName("getSubscriptionPlans").WithTags(Tag);
        routes.MapPost(Plans, (PlanInput input, SubscriptionHandler h, HttpContext http, CancellationToken ct) => h.SavePlanAsync(null, input, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("createSubscriptionPlan").WithTags(Tag);
        routes.MapPut(Plan, (string plan_id, PlanInput input, SubscriptionHandler h, HttpContext http, CancellationToken ct) => h.SavePlanAsync(plan_id, input, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("updateSubscriptionPlan").WithTags(Tag);
        routes.MapDelete(Plan, (string plan_id, SubscriptionHandler h, HttpContext http, CancellationToken ct) => h.DeletePlanAsync(plan_id, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("deleteSubscriptionPlan").WithTags(Tag);
        routes.MapGet(Users, (string? search, int? offset, SubscriptionHandler h, HttpContext http, CancellationToken ct) => h.UsersAsync(search, offset, http, ct))
            .RequireAuthenticatedOnly().WithName("getUserSubscriptions").WithTags(Tag);
        routes.MapPut(User, (string user_id, SubscriptionInput input, SubscriptionHandler h, HttpContext http, CancellationToken ct) => h.AssignAsync(user_id, input, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("assignUserSubscription").WithTags(Tag);
        routes.MapDelete(User, (string user_id, SubscriptionHandler h, HttpContext http, CancellationToken ct) => h.RevokeAsync(user_id, http, ct))
            .RequireAuthenticatedOnly().WithMetadata(new StepUpRequestMetadata()).WithoutIdempotency().WithName("revokeUserSubscription").WithTags(Tag);
    }
}

internal sealed record PlanInput(string? Name, string[]? Engines, double? FiveHourSharePercent = null, double? WeeklySharePercent = null);
internal sealed record SubscriptionInput(string? PlanId, DateTimeOffset? ExpiresAt);
internal sealed record SubscriptionResponse(SubscriptionPlan? Plan, DateTimeOffset? ExpiresAt, bool Active);

/// <summary>Shared-pool limit windows of one engine: the average used percent of its observed accounts and the earliest reset.</summary>
internal sealed record PoolLimitResponse(
    string Provider, double? FiveHourUsedPercent, DateTimeOffset? FiveHourResetsAt, double? WeeklyUsedPercent, DateTimeOffset? WeeklyResetsAt,
    DateTimeOffset? ObservedAt, double? FiveHourShareUsedPercent = null, double? WeeklyShareUsedPercent = null);

/// <summary>What a user consumed of one engine's pool in the current windows, in percentage points of the pool.</summary>
internal sealed record UserUsageResponse(string Provider, double FiveHourUsedPercent, double WeeklyUsedPercent);

internal sealed record MySubscriptionResponse(SubscriptionPlan? Plan, DateTimeOffset? ExpiresAt, bool Active, PoolLimitResponse[] Pool);
internal sealed record UserSubscriptionResponse(string UserId, string? Name, string? Email, SubscriptionResponse Subscription, UserUsageResponse[] Usage);
internal sealed record UserSubscriptionsPage(UserSubscriptionResponse[] Items, bool HasMore);

internal sealed class SubscriptionHandler(
    ModelsDbContext db, ICurrentUser user, IPlatformAuditLog audit, IPlatformMemberDirectory members,
    IModelEngineFactory engines, IPrefixedIdGenerator ids, TimeProvider clock)
{
    private const int PageSize = 50;

    public async Task<IResult> MineAsync(CancellationToken ct)
    {
        var userId = user.UserId;
        var now = clock.GetUtcNow();
        var subscription = await db.UserSubscriptions.AsNoTracking().Include(x => x.Plan).SingleOrDefaultAsync(x => x.UserId == userId, ct);
        var response = ToResponse(subscription, now);
        var accounts = await db.Accounts.AsNoTracking().Where(x => x.TenantId == null && x.Status != ModelAccountStatuses.Disabled).ToListAsync(ct);
        var usage = userId is null || response.Plan is null ? [] : await FairShare.UsageAsync(db, [userId], now, ct);
        var pool = accounts.GroupBy(x => x.Provider).OrderBy(x => x.Key, StringComparer.Ordinal).Select(g =>
        {
            var share = response.Plan is null ? null : FairShare.Compute(g.Key, accounts, usage, now);
            return new PoolLimitResponse(g.Key,
                Average(g.Select(x => (x.FiveHourUsedPercent, x.FiveHourResetsAt)), now),
                g.Select(x => x.FiveHourResetsAt).Where(x => x > now).DefaultIfEmpty().Min(),
                Average(g.Select(x => (x.WeeklyUsedPercent, x.WeeklyResetsAt)), now),
                g.Select(x => x.WeeklyResetsAt).Where(x => x > now).DefaultIfEmpty().Min(),
                g.Max(x => x.ObservedAt),
                share is null ? null : OfShare(share.UserFiveHour, response.Plan!.FiveHourSharePercent),
                share is null ? null : OfShare(share.UserWeekly, response.Plan!.WeeklySharePercent));
        }).ToArray();
        return TypedResults.Ok(new MySubscriptionResponse(response.Plan, response.ExpiresAt, response.Active, pool));
    }

    private static double OfShare(double used, double share) => share <= 0 ? 100 : Math.Round(used / share * 100, 1);

    /// <summary>Mean over the accounts that were observed; a window that already reset counts as unused (null when nothing was observed).</summary>
    private static double? Average(IEnumerable<(double? Percent, DateTimeOffset? ResetsAt)> windows, DateTimeOffset now)
    {
        var observed = windows.Where(x => x.Percent is not null).ToArray();
        return observed.Length == 0 ? null : Math.Round(observed.Average(x => x.ResetsAt > now ? x.Percent!.Value : 0), 1);
    }

    public async Task<IResult> PlansAsync(HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "plans.list", null, false, ct);
        return TypedResults.Ok(await db.SubscriptionPlans.AsNoTracking().OrderBy(x => x.Name).ThenBy(x => x.Id).ToListAsync(ct));
    }

    public async Task<IResult> SavePlanAsync(string? planId, PlanInput input, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, planId is null ? "plans.create" : "plans.update", planId, true, ct);
        var name = input.Name?.Trim();
        var selected = input.Engines?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
        var errors = new Dictionary<string, string[]>();
        if (string.IsNullOrEmpty(name) || name.Length > 100)
        {
            errors["name"] = ["Enter a plan name between 1 and 100 characters."];
        }

        if (selected.Length == 0 || selected.Any(x => engines.Resolve(x) is null))
        {
            errors["engines"] = ["Choose at least one supported engine."];
        }

        var five = input.FiveHourSharePercent ?? 100;
        var weekly = input.WeeklySharePercent ?? 100;
        if (!ValidShare(five))
        {
            errors["five_hour_share_percent"] = ["Enter a percent between 1 and 100."];
        }

        if (!ValidShare(weekly))
        {
            errors["weekly_share_percent"] = ["Enter a percent between 1 and 100."];
        }

        if (errors.Count > 0)
        {
            throw Problems.Validation(errors);
        }

        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        var plan = planId is null
            ? db.SubscriptionPlans.Add(new SubscriptionPlan { Id = ids.Create("spl"), Name = name!, Engines = selected }).Entity
            : await FindPlanAsync(planId, ct);
        plan.Name = name!;
        plan.Engines = selected;
        plan.FiveHourSharePercent = five;
        plan.WeeklySharePercent = weekly;
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return planId is null ? TypedResults.Created((string?)null, plan) : TypedResults.Ok(plan);
    }

    private static bool ValidShare(double value) => double.IsFinite(value) && value is >= 1 and <= 100;

    public async Task<IResult> DeletePlanAsync(string planId, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "plans.delete", planId, true, ct);
        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        var plan = await FindPlanAsync(planId, ct);
        if (await db.UserSubscriptions.AnyAsync(x => x.PlanId == planId, ct))
        {
            throw Problems.Conflict("subscription_plan_assigned", "Plan is assigned", "Reassign or revoke subscriptions using this plan before deleting it.");
        }

        db.SubscriptionPlans.Remove(plan);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    public async Task<IResult> UsersAsync(string? search, int? offset, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "users.list", null, false, ct);
        if (offset < 0 || search?.Length > 200)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["query"] = ["Invalid pagination or search."] });
        }

        var directory = await members.ListAsync(search, offset ?? 0, PageSize + 1, ct);
        var page = directory.Take(PageSize).ToArray();
        var userIds = page.Select(x => x.UserId).ToArray();
        var now = clock.GetUtcNow();
        var subscriptions = await db.UserSubscriptions.AsNoTracking().Include(x => x.Plan)
            .Where(x => userIds.Contains(x.UserId)).ToDictionaryAsync(x => x.UserId, ct);
        var pool = await db.Accounts.AsNoTracking().Where(x => x.TenantId == null && x.Status != ModelAccountStatuses.Disabled).ToListAsync(ct);
        var usage = (await FairShare.UsageAsync(db, userIds, now, ct)).ToLookup(x => x.UserId!);
        return TypedResults.Ok(new UserSubscriptionsPage(page.Select(x =>
        {
            var response = ToResponse(subscriptions.GetValueOrDefault(x.UserId), now);
            var rows = usage[x.UserId].ToArray();
            var consumed = rows.Length == 0 ? [] : pool.Select(a => a.Provider).Distinct().Order(StringComparer.Ordinal)
                .Select(provider => FairShare.Compute(provider, pool, rows, now))
                .Where(s => s.UserFiveHour > 0 || s.UserWeekly > 0)
                .Select(s => new UserUsageResponse(s.Provider, s.UserFiveHour, s.UserWeekly)).ToArray();
            return new UserSubscriptionResponse(x.UserId, x.Name, x.Email, response, consumed);
        }).ToArray(), directory.Count > PageSize));
    }

    public async Task<IResult> AssignAsync(string userId, SubscriptionInput input, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "users.assign", userId, true, ct);
        var now = clock.GetUtcNow();
        if (string.IsNullOrWhiteSpace(input.PlanId) || input.ExpiresAt is not { } expiresAt || expiresAt <= now)
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["subscription"] = ["Choose a plan and a future expiration date."] });
        }

        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        await FindPlanAsync(input.PlanId, ct);
        var subscription = await db.UserSubscriptions.FindAsync([userId], ct);
        if (subscription is null)
        {
            db.UserSubscriptions.Add(new UserSubscription { UserId = userId, PlanId = input.PlanId, ExpiresAt = expiresAt.ToUniversalTime() });
        }
        else
        {
            subscription.PlanId = input.PlanId;
            subscription.ExpiresAt = expiresAt.ToUniversalTime();
        }

        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    public async Task<IResult> RevokeAsync(string userId, HttpContext http, CancellationToken ct)
    {
        await GuardAsync(http, "users.revoke", userId, true, ct);
        await using var transaction = await db.LockAccountAdmissionAsync(ct);
        await db.UserSubscriptions.Where(x => x.UserId == userId).ExecuteDeleteAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }

    private static SubscriptionResponse ToResponse(UserSubscription? subscription, DateTimeOffset now) =>
        new(subscription?.Plan, subscription?.ExpiresAt, subscription is not null && subscription.ExpiresAt > now);

    private async Task<SubscriptionPlan> FindPlanAsync(string id, CancellationToken ct) =>
        await db.SubscriptionPlans.FindAsync([id], ct) ?? throw Problems.NotFound("Subscription plan not found");

    private async Task GuardAsync(HttpContext http, string action, string? resource, bool write, CancellationToken ct)
    {
        if (!user.IsPlatformAdmin)
        {
            throw Problems.Forbidden("Forbidden", "Subscriptions are managed by platform admins.");
        }

        if (write)
        {
            await EndpointAuthorizationExtensions.RequireStepUpAsync(http, string.Empty, user.UserId, ModelPermissions.ManagePool);
        }

        await audit.RecordAsync(new PlatformAuditEntry(user.UserId, null, "models.subscriptions." + action, resource,
            http.Request.Method, http.Request.Path, System.Diagnostics.Activity.Current?.TraceId.ToString()), ct);
    }
}
