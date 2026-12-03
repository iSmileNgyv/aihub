namespace AiHub.Modules.WorkItems.Contracts;

public static class InboxSources
{
    public const string UiTest = "ui_test";
    public const string PreviewError = "preview_error";
    public const string Agent = "agent";
}

/// <summary>A suggestion another module (UI tests, preview, an agent) puts into a user's inbox.</summary>
public sealed record InboxSuggestionDraft(string TenantId, string OwnerId, string Source, string Title, string? Description,
    string? ProjectId = null, string? TaskId = null, IReadOnlyList<string>? Evidence = null);

/// <summary>
/// A problem found automatically (console error, crashed service, an agent's report). <paramref name="Fingerprint"/> identifies the problem
/// (hash of its normalised message and place): the same fingerprint never fills the inbox twice.
/// </summary>
public sealed record InboxSuggestionReport(InboxSuggestionDraft Draft, string Fingerprint);

public enum InboxReportOutcome
{
    /// <summary>A new open suggestion was added.</summary>
    Created,

    /// <summary>The same problem is already open (or was answered recently); only its occurrence count grew.</summary>
    Duplicate,

    /// <summary>The owner already received the maximum of new suggestions of this source this hour; the report was dropped.</summary>
    RateLimited,
}

public sealed record InboxReportResult(InboxReportOutcome Outcome, string? SuggestionId);

public interface IInboxSuggestions
{
    /// <summary>De-duplicates by fingerprint and rate-limits per owner and source; never throws for an over-limit report.</summary>
    Task<InboxReportResult> ReportAsync(InboxSuggestionReport report, CancellationToken cancellationToken);

    /// <summary>Adds an open suggestion for its owner and returns its id (<c>sug_…</c>).</summary>
    Task<string> AddAsync(InboxSuggestionDraft draft, CancellationToken cancellationToken);
}

/// <summary>Builds stable fingerprints: the same problem text with different numbers, ids or spacing yields the same value.</summary>
public static partial class InboxFingerprint
{
    [System.Text.RegularExpressions.GeneratedRegex(@"\d+|0x[0-9a-f]+|[0-9a-f]{8}-[0-9a-f-]{27}", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Variable();

    [System.Text.RegularExpressions.GeneratedRegex(@"\s+", System.Text.RegularExpressions.RegexOptions.CultureInvariant)]
    private static partial System.Text.RegularExpressions.Regex Space();

    public static string Create(params string?[] parts)
    {
        var normalised = string.Join('|', parts.Select(part => Space().Replace(Variable().Replace((part ?? string.Empty).Trim().ToLowerInvariant(), "#"), " ")));
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalised)))[..32];
    }
}
