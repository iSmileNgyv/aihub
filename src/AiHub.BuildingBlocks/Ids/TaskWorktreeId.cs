namespace AiHub.BuildingBlocks.Ids;

public static class TaskWorktreeId
{
    public const string TaskIdPrefix = "tsk";

    public static string Prefix(string projectId) => $"{projectId}-{TaskIdPrefix}_";

    public static bool IsForProject(string projectId, string worktreeId) =>
        worktreeId.StartsWith(Prefix(projectId), StringComparison.Ordinal);
}
