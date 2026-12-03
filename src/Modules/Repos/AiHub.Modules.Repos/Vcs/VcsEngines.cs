using AiHub.BuildingBlocks.Errors;

namespace AiHub.Modules.Repos.Vcs;

internal static class VcsEngineNames
{
    public const string Git = "git";
    public const string ChronoVcs = "chronovcs";
}

internal static class MergeMethods
{
    public const string Merge = "merge";
    public const string Squash = "squash";
    public const string Rebase = "rebase";
}

/// <summary>What differs between the engines of a project (chosen once per project, never switched).</summary>
internal interface IVcsEngine
{
    string Name { get; }

    /// <summary>Pull request merge methods this engine allows.</summary>
    IReadOnlyList<string> MergeMethods { get; }

    /// <summary>Whether a pull can rebase local work onto the remote branch.</summary>
    bool CanRebasePull { get; }

    /// <summary>Tags (git) or releases (ChronoVCS).</summary>
    string TagNoun { get; }
}

internal sealed class GitEngine : IVcsEngine
{
    public string Name => VcsEngineNames.Git;
    public IReadOnlyList<string> MergeMethods { get; } = [Vcs.MergeMethods.Merge, Vcs.MergeMethods.Squash, Vcs.MergeMethods.Rebase];
    public bool CanRebasePull => true;
    public string TagNoun => "tag";
}

internal sealed class ChronoVcsEngine : IVcsEngine
{
    public string Name => VcsEngineNames.ChronoVcs;
    public IReadOnlyList<string> MergeMethods { get; } = [Vcs.MergeMethods.Merge];
    public bool CanRebasePull => false;
    public string TagNoun => "release";
}

internal static class VcsEngines
{
    private static readonly GitEngine GitInstance = new();
    private static readonly ChronoVcsEngine ChronoInstance = new();

    public static IVcsEngine For(string? name) => name == VcsEngineNames.ChronoVcs ? ChronoInstance : GitInstance;
}

/// <summary>Maps engine failures (station error codes) to ProblemDetails with human recovery actions (<c>VcsProblemCode</c>).</summary>
internal static class VcsProblems
{
    public const string NonFastForward = "non_fast_forward";
    public const string IndexLocked = "index_locked";
    public const string DirtyCheckout = "dirty_checkout";
    public const string ProtectedBranch = "protected_branch";
    public const string ReleaseMode = "release_mode";
    public const string DetachedHead = "detached_head";

    public static ProblemException From(IVcsEngine engine, string code, string? message)
    {
        var detail = string.IsNullOrWhiteSpace(message) ? null : message;
        return code switch
        {
            "repository_access_required" or "repository_access_forbidden" =>
                new ProblemException(code == "repository_access_required" ? 401 : 403, "repository_access_required",
                    "Repository access is required", actions: [Action("Add repository access", "GET", "/settings/repositories")]),
            NonFastForward => new ProblemException(409, code, "The remote has newer work than your branch", detail, actions:
                [Action("Pull and merge", "POST", "#pull"), .. engine.CanRebasePull ? [Action("Rebase", "POST", "#rebase")] : Array.Empty<ProblemAction>(),
                    Action("Show commits", "GET", "#history")]),
            IndexLocked => new ProblemException(409, code, "Another process is using the repository", detail,
                actions: [Action("Clear the lock", "POST", "#unlock")]),
            DirtyCheckout => new ProblemException(409, code, "Uncommitted changes are in the way", detail,
                actions: [Action("Stash and switch", "POST", "#stash-switch"), Action("Commit first", "GET", "#changes")]),
            ProtectedBranch => new ProblemException(403, code, "This branch is protected", detail,
                actions: [Action("Open a new branch", "GET", "#new-branch"), Action("Open a pull request", "GET", "#pr")]),
            ReleaseMode => new ProblemException(403, code, "The repository is in release mode", detail,
                actions: [Action("Open a new branch", "GET", "#new-branch"), Action("Open a pull request", "GET", "#pr")]),
            DetachedHead => new ProblemException(409, code, "You are not on a branch", detail,
                actions: [Action("Create a branch", "GET", "#new-branch"), Action("Back to the branch", "POST", "#back-branch")]),
            "not_found" => Problems.NotFound("Repository not found on the server", detail),
            "invalid_input" => Problems.BadRequest("invalid_input", "The version control request is invalid", detail),
            "task_internal_changes" => Problems.Conflict(code, "The task branch contains internal workspace files", detail),
            "merge_conflict" => Problems.Conflict(code, "The branches conflict", detail),
            "tracking_unavailable" => Problems.Conflict(code, "Tracked workspace paths are unavailable", detail),
            "unsupported" => new ProblemException(422, "unsupported", "Not supported by this engine", detail),
            _ => new ProblemException(502, "vcs_failed", "The version control command failed", detail),
        };
    }

    private static ProblemAction Action(string label, string method, string href) => new(label, method, href);

    public static bool IsVcsCode(string code) =>
        code is NonFastForward or IndexLocked or DirtyCheckout or ProtectedBranch or ReleaseMode or DetachedHead;
}
