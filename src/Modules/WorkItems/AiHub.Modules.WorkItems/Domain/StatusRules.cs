namespace AiHub.Modules.WorkItems.Domain;

internal static class StatusCategories
{
    public const string Backlog = "backlog";
    public const string Unstarted = "unstarted";
    public const string Started = "started";
    public const string Done = "done";
    public const string Canceled = "canceled";

    public static IReadOnlyList<string> All { get; } = [Backlog, Unstarted, Started, Done, Canceled];

    public static bool IsValid(string? value) => value is not null && All.Contains(value);

    /// <summary>Done and canceled items are finished: they set <c>completed_at</c> and stop following their task.</summary>
    public static bool IsClosed(string category) => category is Done or Canceled;
}

/// <summary>Keys of the seeded system statuses.</summary>
internal static class StatusKeys
{
    public const string Backlog = "backlog";
    public const string Todo = "todo";
    public const string InProgress = "in_progress";
    public const string Review = "review";
    public const string Done = "done";
    public const string Canceled = "canceled";
}

internal sealed record DefaultStatus(string Key, string Name, string Category, string Color);

internal static class StatusRules
{
    public static IReadOnlyList<DefaultStatus> Defaults { get; } =
    [
        new(StatusKeys.Backlog, "Backlog", StatusCategories.Backlog, "#94a3b8"),
        new(StatusKeys.Todo, "To do", StatusCategories.Unstarted, "#60a5fa"),
        new(StatusKeys.InProgress, "In progress", StatusCategories.Started, "#f59e0b"),
        new(StatusKeys.Review, "Review", StatusCategories.Started, "#a78bfa"),
        new(StatusKeys.Done, "Done", StatusCategories.Done, "#22c55e"),
        new(StatusKeys.Canceled, "Canceled", StatusCategories.Canceled, "#ef4444"),
    ];

    /// <summary>The legacy <c>status</c> enum (backlog, todo, in_progress, review, done) derived from a status.</summary>
    public static string Legacy(string category, string? key) => category switch
    {
        StatusCategories.Backlog => StatusKeys.Backlog,
        StatusCategories.Unstarted => StatusKeys.Todo,
        StatusCategories.Started => key == StatusKeys.Review ? StatusKeys.Review : StatusKeys.InProgress,
        _ => StatusKeys.Done,
    };

    /// <summary>The system status key a legacy <c>status</c> value writes to, or null when the value is unknown.</summary>
    public static string? KeyOfLegacy(string? legacy) =>
        Defaults.Any(x => x.Key == legacy && x.Key != StatusKeys.Canceled) ? legacy : null;

    /// <summary>
    /// What a task or pull request implies for an item: merged -> done, open pull request -> review, a running task -> in progress.
    /// Returns the system key to move to, or null to keep the status (never moves a finished item, never moves back from review).
    /// </summary>
    public static string? FollowKey(string currentCategory, string? currentKey, bool taskActive, string? pullRequestState)
    {
        if (StatusCategories.IsClosed(currentCategory))
        {
            return null;
        }

        if (pullRequestState == "merged")
        {
            return StatusKeys.Done;
        }

        if (pullRequestState == "open")
        {
            return currentKey == StatusKeys.Review ? null : StatusKeys.Review;
        }

        return taskActive && currentCategory is StatusCategories.Backlog or StatusCategories.Unstarted ? StatusKeys.InProgress : null;
    }
}

internal static class Assignees
{
    public const string User = "user";
    public const string Agent = "agent";

    public static bool IsAgent(string? type) => type == Agent;
}
