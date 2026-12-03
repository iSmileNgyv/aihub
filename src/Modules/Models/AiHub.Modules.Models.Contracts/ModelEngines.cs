using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Models.Contracts;

public static class ModelProviders
{
    public const string OpenAi = "openai";
    public const string Anthropic = "anthropic";
    public const string ClaudeCode = "claude-code";
    public const string Codex = "codex";
    public const string Gemini = "gemini";
    public const string Google = "google";
}

public static class ModelEngineKinds
{
    public const string Api = "api";
    public const string Cli = "cli";
}

public interface IModelEngine
{
    string Provider { get; }
    string Kind { get; }

    /// <summary>Validates credential input. Implementations currently check for a nonblank value only.</summary>
    ValueTask<bool> ValidateCredentialAsync(string credential, CancellationToken cancellationToken);
}

public interface IModelEngineFactory
{
    IModelEngine? Resolve(string? provider, string? kind = null);
}

/// <summary>Checks whether a caller may reference an account for the selected provider.</summary>
public interface IModelAccountAccess
{
    Task<bool> CanUseAsync(Subject caller, string accountId, string provider, CancellationToken cancellationToken);
}

public static class ModelAuthKinds
{
    public const string OAuthToken = "oauth_token";
    public const string ApiKey = "api_key";
    public const string AuthFile = "auth_file";
    public static readonly string[] All = [OAuthToken, ApiKey, AuthFile];
}

public static class ModelAccountStatuses
{
    public const string Active = "active";
    public const string RateLimited = "rate_limited";
    public const string Expired = "expired";
    public const string Disabled = "disabled";
}

public enum CredentialSource
{
    /// <summary>No account: the station uses what its OS user is logged in with (local development).</summary>
    Ambient,
    Own,
    Pool,
    /// <summary>Nothing usable; see <see cref="CredentialResolution.Reason"/>.</summary>
    Unavailable,
}

/// <summary>
/// The account chosen for one task step. <see cref="Env"/> holds the secret environment variables (never argv or logs);
/// File credentials are delivered as job secrets and materialized only by the station.
/// </summary>
public sealed record CredentialResolution(
    CredentialSource Source, string? AccountId, IReadOnlyDictionary<string, string> Env, string? Reason = null, string? ReasonCode = null,
    string? PoolUsageId = null)
{
    public static CredentialResolution Ambient { get; } = new(CredentialSource.Ambient, null, new Dictionary<string, string>());

    public static CredentialResolution None(string code, string reason) =>
        new(CredentialSource.Unavailable, null, new Dictionary<string, string>(), reason, code);
}

/// <summary>One provider limit window: percent used (0..100) and when it resets.</summary>
public sealed record LimitWindow(double UsedPercent, DateTimeOffset ResetsAt);

/// <summary>The provider's own 5-hour and weekly limit windows, as seen in a run (either may be missing).</summary>
public sealed record AccountLimits(LimitWindow? FiveHour, LimitWindow? Weekly);

public enum AccountOutcome { Ok, RateLimited, Expired }

public static class ModelAccountWaitCodes
{
    public const string SubscriptionRequired = "subscription_required";
    public const string EngineNotIncluded = "engine_not_included";
    public const string PoolBlocked = "pool_blocked";
    public const string PoolExhausted = "pool_exhausted";
    public const string PoolShareExceeded = "pool_share_exceeded";
    public const string AccountUnusable = "account_unusable";
}

/// <summary>Chooses the account for a task step and records how it went.</summary>
public interface IModelCredentialResolver
{
    /// <summary>
    /// Explicit account (if the agent names one the caller may use) > the caller's own account of the engine > a tenant
    /// account > the platform pool (least recently used active account, unless blocked or out of quota).
    /// </summary>
    Task<CredentialResolution> ResolveAsync(
        Subject caller, string provider, string? accountId, string? projectId, IReadOnlyCollection<string> excluded, CancellationToken cancellationToken, string? taskId = null);

    /// <summary>Stores the latest provider limit percentages of an account and, for a pool run, the run's consumed percentage points.</summary>
    Task ObserveLimitsAsync(string accountId, string tenantId, AccountLimits limits, CancellationToken cancellationToken, string? poolUsageId = null);

    /// <summary>Records the result of a step; <paramref name="resetsAt"/> is the CLI-reported reset time of a rate limit.</summary>
    Task ReportAsync(string accountId, string tenantId, AccountOutcome outcome, DateTimeOffset? resetsAt, double minutes, CancellationToken cancellationToken, string? poolUsageId = null);
}

/// <summary>Finds a usage/rate limit in CLI output and the reset time when the CLI prints one.</summary>
public static partial class AgentLimitDetector
{
    public sealed record Limit(DateTimeOffset? ResetsAt);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"usage limit|rate[ _-]?limit|hit your limit|limit reached|quota (?:exceeded|exhausted|will reset)|resource[_ ]exhausted|too many requests|\b429\b|out of (credits|usage)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex LimitPattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"limit reached\|(\d{10})", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex EpochPattern();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?:try again|resets?)(?: at| on| in)?[: ]+(?<when>[A-Z][a-z]{2} \d{1,2}(?:st|nd|rd|th)?,? (?:\d{4},? )?\d{1,2}:\d{2} ?[AP]M|\d{1,2}(?::\d{2})? ?[ap]m|(?<h>\d+) ?hours?(?: (?<m>\d+) ?min\w*)?|(?<m2>\d+) ?min\w*)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ResetPattern();

    [System.Text.RegularExpressions.GeneratedRegex(
        @"token (?:has )?expired|expired (?:access|oauth|refresh) token|invalid[_ ](?:api[_ ]key|grant)|incorrect api key|authentication_error|not logged in|please run /login|invalid bearer token|oauth (?:access )?token is invalid|invalid authorization header",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex ExpiredPattern();

    public static bool CredentialExpired(string? text) => text is not null && ExpiredPattern().IsMatch(text);

    [System.Text.RegularExpressions.GeneratedRegex(
        @"(?:retry[_ ]?delay[""']?[:= ]+[""']?|reset(?:s| will reset)? after )(?<wait>(?:\d+h)?(?:\d+m)?(?:\d+(?:\.\d+)?s)?)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex CompactResetPattern();

    [System.Text.RegularExpressions.GeneratedRegex(@"(?:(?<hours>\d+)h)?(?:(?<minutes>\d+)m)?(?:(?<seconds>\d+(?:\.\d+)?)s)?",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex CompactDurationPattern();

    public static Limit? Detect(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text) || !LimitPattern().IsMatch(text))
        {
            return null;
        }

        if (EpochPattern().Match(text) is { Success: true } epoch)
        {
            return new Limit(DateTimeOffset.FromUnixTimeSeconds(long.Parse(epoch.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)));
        }

        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var compact = CompactResetPattern().Match(text).Groups["wait"].Value;
        if (compact.Length > 0)
        {
            var duration = CompactDurationPattern().Match(compact);
            static double Part(System.Text.RegularExpressions.Match match, string name) =>
                double.TryParse(match.Groups[name].Value, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0;
            var seconds = Part(duration, "hours") * 3600 + Part(duration, "minutes") * 60 + Part(duration, "seconds");
            if (seconds > 0 && seconds <= TimeSpan.FromDays(365).TotalSeconds)
            {
                return new Limit(now.AddSeconds(seconds));
            }
        }

        var reset = ResetPattern().Match(text);
        if (!reset.Success)
        {
            return new Limit(null);
        }

        if (reset.Groups["h"].Success)
        {
            var minutes = int.Parse(reset.Groups["h"].Value, inv) * 60 + (reset.Groups["m"].Success ? int.Parse(reset.Groups["m"].Value, inv) : 0);
            return new Limit(now.AddMinutes(minutes));
        }

        if (reset.Groups["m2"].Success)
        {
            return new Limit(now.AddMinutes(int.Parse(reset.Groups["m2"].Value, inv)));
        }

        var when = System.Text.RegularExpressions.Regex.Replace(reset.Groups["when"].Value, @"(\d)(st|nd|rd|th)", "$1").Replace(",", "");
        string[] formats = ["MMM d yyyy h:mm tt", "MMM d h:mm tt", "MMM d yyyy h:mmtt", "h tt", "h:mm tt", "htt", "h:mmtt"];
        if (DateTimeOffset.TryParseExact(when.Trim(), formats, inv, System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AllowWhiteSpaces, out var parsed))
        {
            var timeOnly = !char.IsLetter(when.TrimStart()[0]);
            if (timeOnly)
            {
                parsed = new DateTimeOffset(now.Year, now.Month, now.Day, parsed.Hour, parsed.Minute, 0, TimeSpan.Zero);
            }
            else if (!when.Contains(now.Year.ToString(inv), StringComparison.Ordinal))
            {
                parsed = new DateTimeOffset(now.Year, parsed.Month, parsed.Day, parsed.Hour, parsed.Minute, 0, TimeSpan.Zero);
            }

            if (parsed <= now)
            {
                parsed = timeOnly ? parsed.AddDays(1) : parsed.AddYears(1);
            }

            return new Limit(parsed);
        }

        return new Limit(null);
    }
}

/// <summary>A tenant model account, as other modules may see it (no credential).</summary>
public sealed record ModelAccountRef(string TenantId, string AccountId, string Provider, string? OwnerUserId);

public interface IModelAccountCatalog
{
    /// <summary>Usable (not disabled) tenant accounts of one workspace, or of every workspace when <paramref name="tenantId"/> is null.</summary>
    Task<IReadOnlyList<ModelAccountRef>> ListTenantAccountsAsync(string? tenantId, CancellationToken cancellationToken);
}
