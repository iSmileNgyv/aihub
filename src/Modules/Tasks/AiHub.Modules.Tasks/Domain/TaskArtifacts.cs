namespace AiHub.Modules.Tasks.Domain;

internal sealed class TaskFileRow
{
    public required string TaskId { get; init; }
    public required string Path { get; init; }
    public string? OldPath { get; init; }
    public required string Change { get; init; }
    public int Additions { get; init; }
    public int Deletions { get; init; }
    public bool Binary { get; init; }
    public string? UnifiedDiff { get; init; }
    public string? Diff { get; init; }
}

internal sealed class TaskTestRow
{
    public required string TaskId { get; init; }
    public required string Id { get; init; }
    public required string Data { get; init; }
}
