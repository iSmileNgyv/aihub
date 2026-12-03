using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Models.Features;

/// <summary>One provider's pool state for one user: the pool's average used percent and the share of it the user consumed, per window.</summary>
internal sealed record ProviderShare(
    string Provider, double PoolFiveHour, double PoolWeekly, double UserFiveHour, double UserWeekly,
    DateTimeOffset? FiveHourResetsAt, DateTimeOffset? WeeklyResetsAt, bool Observed);

/// <summary>
/// Fair share of a shared provider limit. A user's usage is the sum of the percentage points their runs consumed on pool accounts
/// inside the current window, divided by the number of accounts (the pool's average). Free capacity may be borrowed: only when the
/// pool itself is at or above the admin threshold does a user over their plan share have to wait for the window to reset.
/// </summary>
internal static class FairShare
{
    public static readonly TimeSpan FiveHourWindow = TimeSpan.FromHours(5);
    public static readonly TimeSpan WeeklyWindow = TimeSpan.FromDays(7);

    /// <summary>Start of the window an account is currently in; a window never observed is assumed to be the trailing one.</summary>
    private static DateTimeOffset Start(DateTimeOffset? resetsAt, TimeSpan length, DateTimeOffset now) =>
        resetsAt is { } at ? (at > now ? at - length : at) : now - length;

    private static double Open(double? percent, DateTimeOffset? resetsAt, DateTimeOffset now) =>
        percent is null ? 0 : resetsAt > now ? percent.Value : 0;

    public static async Task<double> ThresholdAsync(ModelsDbContext db, CancellationToken ct) =>
        await db.PoolSettings.AsNoTracking().Select(x => (double?)x.FairShareThresholdPercent).FirstOrDefaultAsync(ct) ?? PoolSettings.DefaultThresholdPercent;

    /// <summary>Per-user usage rows that can still count in a current window (the longest window is a week).</summary>
    public static async Task<List<PoolUsage>> UsageAsync(ModelsDbContext db, IReadOnlyCollection<string> userIds, DateTimeOffset now, CancellationToken ct)
    {
        var since = now - WeeklyWindow;
        return await db.PoolUsage.AsNoTracking().Where(x => x.UserId != null && userIds.Contains(x.UserId) && x.At >= since).ToListAsync(ct);
    }

    public static ProviderShare Compute(string provider, IReadOnlyCollection<ModelAccount> accounts, IEnumerable<PoolUsage> userUsage, DateTimeOffset now)
    {
        var pool = accounts.Where(x => x.Provider == provider && x.Status != ModelAccountStatuses.Disabled).ToArray();
        var count = Math.Max(1, pool.Length);
        var byId = pool.ToDictionary(x => x.Id);
        double five = 0, weekly = 0;
        foreach (var row in userUsage)
        {
            if (!byId.TryGetValue(row.AccountId, out var account))
            {
                continue;
            }

            if (row.At >= Start(account.FiveHourResetsAt, FiveHourWindow, now))
            {
                five += row.FiveHourDeltaPercent ?? 0;
            }

            if (row.At >= Start(account.WeeklyResetsAt, WeeklyWindow, now))
            {
                weekly += row.WeeklyDeltaPercent ?? 0;
            }
        }

        var observed = pool.Where(x => x.ObservedAt is not null).ToArray();
        return new(provider,
            observed.Length == 0 ? 0 : Math.Round(observed.Average(x => Open(x.FiveHourUsedPercent, x.FiveHourResetsAt, now)), 1),
            observed.Length == 0 ? 0 : Math.Round(observed.Average(x => Open(x.WeeklyUsedPercent, x.WeeklyResetsAt, now)), 1),
            Math.Round(five / count, 1), Math.Round(weekly / count, 1),
            pool.Select(x => x.FiveHourResetsAt).Where(x => x > now).DefaultIfEmpty().Min(),
            pool.Select(x => x.WeeklyResetsAt).Where(x => x > now).DefaultIfEmpty().Min(),
            observed.Length > 0);
    }

    /// <summary>The window a user has to wait for, or null when they may run: over their share while the pool is at/above the threshold.</summary>
    public static (string Window, DateTimeOffset? OpensAt)? Exceeded(ProviderShare share, SubscriptionPlan plan, double threshold)
    {
        if (share.PoolFiveHour >= threshold && share.UserFiveHour >= plan.FiveHourSharePercent)
        {
            return ("five_hour", share.FiveHourResetsAt);
        }

        if (share.PoolWeekly >= threshold && share.UserWeekly >= plan.WeeklySharePercent)
        {
            return ("weekly", share.WeeklyResetsAt);
        }

        return null;
    }

    /// <summary>The account with the lowest used percent (the busier window decides); ties go to the least recently used.</summary>
    public static ModelAccount? PickLeastUsed(IEnumerable<ModelAccount> accounts, string provider, DateTimeOffset now, IReadOnlyCollection<string> excluded) =>
        accounts.Where(x => x.Provider == provider && !excluded.Contains(x.Id) && AccountSelection.Selectable(x, now))
            .OrderBy(x => Math.Max(Open(x.FiveHourUsedPercent, x.FiveHourResetsAt, now), Open(x.WeeklyUsedPercent, x.WeeklyResetsAt, now)))
            .ThenBy(x => x.LastUsedAt ?? DateTimeOffset.MinValue).ThenBy(x => x.CreatedAt).ThenBy(x => x.Id, StringComparer.Ordinal)
            .FirstOrDefault();
}
