using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace AiHub.Modules.Models.Persistence;

internal sealed class ModelsDbContext(DbContextOptions<ModelsDbContext> options) : DbContext(options)
{
    public DbSet<ModelAccount> Accounts => Set<ModelAccount>();
    public DbSet<PoolRule> PoolRules => Set<PoolRule>();
    public DbSet<PoolUsage> PoolUsage => Set<PoolUsage>();
    public DbSet<PoolSettings> PoolSettings => Set<PoolSettings>();
    public DbSet<SubscriptionPlan> SubscriptionPlans => Set<SubscriptionPlan>();
    public DbSet<UserSubscription> UserSubscriptions => Set<UserSubscription>();

    public async Task<IDbContextTransaction> LockAccountAdmissionAsync(CancellationToken ct)
    {
        var transaction = await Database.BeginTransactionAsync(ct);
        try
        {
            // Account rotation and user quota admission share the same short transaction across workers.
            await Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock(hashtext('aihub.models.account_admission'))", ct);
            return transaction;
        }
        catch
        {
            await transaction.DisposeAsync();
            throw;
        }
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.HasDefaultSchema(ModelsModule.Schema);
        model.Entity<ModelAccount>(account =>
        {
            account.ToTable("model_accounts");
            account.HasKey(x => x.Id);
            account.Property(x => x.Id).HasColumnName("id");
            account.Property(x => x.TenantId).HasColumnName("tenant_id");
            account.Property(x => x.OwnerUserId).HasColumnName("owner_user_id");
            account.Property(x => x.Provider).HasColumnName("provider");
            account.Property(x => x.Label).HasColumnName("label");
            account.Property(x => x.AuthKind).HasColumnName("auth_kind");
            account.Property(x => x.ProtectedCredential).HasColumnName("protected_credential");
            account.Property(x => x.Status).HasColumnName("status");
            account.Property(x => x.RateLimitedUntil).HasColumnName("rate_limited_until");
            account.Property(x => x.LastUsedAt).HasColumnName("last_used_at");
            account.Property(x => x.UseCount).HasColumnName("use_count");
            account.Property(x => x.MinutesUsed).HasColumnName("minutes_used");
            account.Property(x => x.CreatedAt).HasColumnName("created_at");
            account.Property(x => x.FiveHourUsedPercent).HasColumnName("five_hour_used_percent");
            account.Property(x => x.FiveHourResetsAt).HasColumnName("five_hour_resets_at");
            account.Property(x => x.WeeklyUsedPercent).HasColumnName("weekly_used_percent");
            account.Property(x => x.WeeklyResetsAt).HasColumnName("weekly_resets_at");
            account.Property(x => x.ObservedAt).HasColumnName("observed_at");
            account.HasIndex(x => new { x.TenantId, x.Id });
            account.HasIndex(x => new { x.Provider, x.Status });
        });
        model.Entity<PoolRule>(rule =>
        {
            rule.ToTable("pool_rules");
            rule.HasKey(x => x.Id);
            rule.Property(x => x.Id).HasColumnName("id");
            rule.Property(x => x.TenantId).HasColumnName("tenant_id");
            rule.Property(x => x.ProjectId).HasColumnName("project_id");
            rule.Property(x => x.Blocked).HasColumnName("blocked");
            rule.HasIndex(x => new { x.TenantId, x.ProjectId }).IsUnique();
        });
        model.Entity<SubscriptionPlan>(plan =>
        {
            plan.ToTable("subscription_plans");
            plan.HasKey(x => x.Id);
            plan.Property(x => x.Id).HasColumnName("id");
            plan.Property(x => x.Name).HasColumnName("name").HasMaxLength(100);
            plan.Property(x => x.Engines).HasColumnName("engines");
            plan.Property(x => x.FiveHourSharePercent).HasColumnName("five_hour_share_percent").HasDefaultValue(100d);
            plan.Property(x => x.WeeklySharePercent).HasColumnName("weekly_share_percent").HasDefaultValue(100d);
        });
        model.Entity<PoolSettings>(settings =>
        {
            settings.ToTable("pool_settings");
            settings.HasKey(x => x.Id);
            settings.Property(x => x.Id).HasColumnName("id");
            settings.Property(x => x.FairShareThresholdPercent).HasColumnName("fair_share_threshold_percent");
        });
        model.Entity<UserSubscription>(subscription =>
        {
            subscription.ToTable("user_subscriptions");
            subscription.HasKey(x => x.UserId);
            subscription.Property(x => x.UserId).HasColumnName("user_id");
            subscription.Property(x => x.PlanId).HasColumnName("plan_id");
            subscription.Property(x => x.ExpiresAt).HasColumnName("expires_at");
            subscription.HasOne(x => x.Plan).WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Restrict);
        });
        model.Entity<PoolUsage>(usage =>
        {
            usage.ToTable("pool_usage");
            usage.HasKey(x => x.Id);
            usage.Property(x => x.Id).HasColumnName("id");
            usage.Property(x => x.UserId).HasColumnName("user_id");
            usage.Property(x => x.TenantId).HasColumnName("tenant_id");
            usage.Property(x => x.ProjectId).HasColumnName("project_id");
            usage.Property(x => x.AccountId).HasColumnName("account_id");
            usage.Property(x => x.TaskId).HasColumnName("task_id");
            usage.Property(x => x.Finished).HasColumnName("finished");
            usage.Property(x => x.At).HasColumnName("at");
            usage.Property(x => x.Minutes).HasColumnName("minutes");
            usage.Property(x => x.FiveHourStartPercent).HasColumnName("five_hour_start_percent");
            usage.Property(x => x.FiveHourDeltaPercent).HasColumnName("five_hour_delta_percent");
            usage.Property(x => x.WeeklyStartPercent).HasColumnName("weekly_start_percent");
            usage.Property(x => x.WeeklyDeltaPercent).HasColumnName("weekly_delta_percent");
            usage.HasIndex(x => new { x.TenantId, x.At });
            usage.HasIndex(x => new { x.UserId, x.At });
        });
    }
}

/// <summary>
/// An AI account. <c>TenantId</c> null = platform pool ("system"); otherwise a tenant account, owned by one user
/// (<c>OwnerUserId</c>) or, for legacy rows, shared by the tenant.
/// </summary>
internal sealed class ModelAccount
{
    internal const string IdPrefix = "mac";

    public required string Id { get; init; }
    public string? TenantId { get; init; }
    public string? OwnerUserId { get; init; }
    public required string Provider { get; init; }
    public required string Label { get; set; }
    public string AuthKind { get; init; } = "api_key";
    public required string ProtectedCredential { get; init; }
    public string Status { get; set; } = "active";
    public DateTimeOffset? RateLimitedUntil { get; set; }
    public DateTimeOffset? LastUsedAt { get; set; }
    public long UseCount { get; set; }
    public double MinutesUsed { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Latest provider-reported limit windows (percent 0..100) seen in a run; null until observed.</summary>
    public double? FiveHourUsedPercent { get; set; }
    public DateTimeOffset? FiveHourResetsAt { get; set; }
    public double? WeeklyUsedPercent { get; set; }
    public DateTimeOffset? WeeklyResetsAt { get; set; }
    public DateTimeOffset? ObservedAt { get; set; }

    public bool IsSystem => TenantId is null;
}

/// <summary>Block for the pool, per tenant or per project of a tenant.</summary>
internal sealed class PoolRule
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public string? ProjectId { get; init; }
    public bool Blocked { get; set; }
}

/// <summary>One pool execution attempt. Task quotas count distinct tasks, and minutes are recorded per attempt.</summary>
internal sealed class PoolUsage
{
    public string? UserId { get; init; } // Historical attempts may lack a user.
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public string? ProjectId { get; init; }
    public required string AccountId { get; init; }
    public string? TaskId { get; init; }
    public bool Finished { get; set; }
    public DateTimeOffset At { get; init; }
    public double Minutes { get; set; }

    /// <summary>Account limit percent when the run started and how many percentage points the run consumed (fair-share input).</summary>
    public double? FiveHourStartPercent { get; set; }
    public double? FiveHourDeltaPercent { get; set; }
    public double? WeeklyStartPercent { get; set; }
    public double? WeeklyDeltaPercent { get; set; }
}

internal sealed class SubscriptionPlan
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string[] Engines { get; set; }

    /// <summary>Share of one provider limit window (percent 1..100) a subscriber may use while the pool is busy.</summary>
    public double FiveHourSharePercent { get; set; } = 100;
    public double WeeklySharePercent { get; set; } = 100;
}

/// <summary>Singleton (id <c>default</c>): once the pool's used percent reaches the threshold, users over their plan share wait.</summary>
internal sealed class PoolSettings
{
    public const string DefaultId = "default";
    public const double DefaultThresholdPercent = 70;
    public string Id { get; init; } = DefaultId;
    public double FairShareThresholdPercent { get; set; } = DefaultThresholdPercent;
}

internal sealed class UserSubscription
{
    public required string UserId { get; init; }
    public required string PlanId { get; set; }
    public SubscriptionPlan Plan { get; set; } = null!;
    public DateTimeOffset ExpiresAt { get; set; }
}
