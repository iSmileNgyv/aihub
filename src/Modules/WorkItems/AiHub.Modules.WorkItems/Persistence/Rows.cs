namespace AiHub.Modules.WorkItems.Persistence;

internal sealed class WorkItemRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public long Number { get; init; }
    public required string Title { get; set; }
    public string Description { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
    public string? SprintId { get; set; }
    public string? SpaceId { get; set; }
    public string? ParentId { get; set; }
    public required string StatusId { get; set; }
    public string Priority { get; set; } = "none";
    public string[] ResourceIds { get; set; } = [];
    public string[] Labels { get; set; } = [];
    public string? AssigneeType { get; set; }
    public string? AssigneeId { get; set; }
    public required string ReporterId { get; init; }
    public DateOnly? DueOn { get; set; }
    public DateOnly? StartOn { get; set; }
    public string Checklist { get; set; } = "[]";
    public string Rank { get; set; } = string.Empty;
    public string? TaskId { get; set; }
    public string? PullRequestId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }

    public DateTimeOffset? ScheduleStartsAt { get; set; }
    public int? ScheduleDurationMinutes { get; set; }
    public string? ScheduleRecurrence { get; set; }
    public bool ScheduleAutoStart { get; set; }
    public DateTimeOffset? ScheduleNextRunAt { get; set; }

    /// <summary>Bumped whenever the schedule changes; a fired timer carrying an older version does nothing.</summary>
    public int ScheduleVersion { get; set; }
}

internal sealed class StatusRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string Name { get; set; }
    public required string Category { get; init; }
    public string? Color { get; set; }
    public int Position { get; set; }
    public string? ProjectId { get; init; }
    public string? SpaceId { get; init; }
    public string? OwnerId { get; init; }

    /// <summary>Set on the seeded system statuses only.</summary>
    public string? Key { get; init; }

    public bool System => Key is not null;
}

internal sealed class SpaceRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string OwnerId { get; init; }
    public required string Name { get; set; }
    public string? Color { get; set; }
}

internal sealed class SprintRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public string? ProjectId { get; init; }
    public required string Name { get; set; }
    public string Goal { get; set; } = string.Empty;
    public string State { get; set; } = "planned";
    public DateOnly StartsOn { get; set; }
    public DateOnly EndsOn { get; set; }
}

internal sealed class CommentRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string WorkItemId { get; init; }
    public required string AuthorType { get; init; }
    public required string AuthorId { get; init; }
    public required string Body { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
}

internal sealed class ActivityRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string WorkItemId { get; init; }
    public required string ActorType { get; init; }
    public required string ActorId { get; init; }
    public required string Kind { get; init; }
    public string Data { get; init; } = "{}";
    public DateTimeOffset At { get; init; }
}

internal sealed class SuggestionRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string OwnerId { get; init; }
    public required string Source { get; init; }
    public required string Title { get; init; }
    public string Description { get; init; } = string.Empty;
    public string? ProjectId { get; init; }
    public string? TaskId { get; init; }
    public string Evidence { get; init; } = "[]";
    public string Proposed { get; init; } = "{}";
    public string State { get; set; } = "open";
    public string? WorkItemId { get; set; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Identifies an automatically found problem; null for suggestions added without de-duplication.</summary>
    public string? Fingerprint { get; init; }
    public int Occurrences { get; set; } = 1;
    public DateTimeOffset? LastSeenAt { get; set; }
}

internal sealed class CounterRow
{
    public required string TenantId { get; init; }
    public long Value { get; set; }
}
