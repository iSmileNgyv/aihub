using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Runners.Contracts;

public static class RunnerPermissions
{
    public const string Module = "runners";

    public static readonly PermissionKey Read = new("runners.read");
    public static readonly PermissionKey Metrics = new("runners.metrics");
    public static readonly PermissionKey Enroll = new("runners.enroll");
    public static readonly PermissionKey Revoke = new("runners.revoke");

    /// <summary>Runs a station tool on a runner directly (dev/diagnostics); modules use <see cref="IRunnerJobDispatcher"/>.</summary>
    public static readonly PermissionKey VcsRead = new("runners.vcs.read");
    public static readonly PermissionKey VcsWrite = new("runners.vcs.write");
    public static readonly PermissionKey VcsRollback = new("runners.vcs.rollback");
    public static readonly PermissionKey FilesRead = new("runners.files.read");
    public static readonly PermissionKey DockerRead = new("runners.docker.read");

    public static readonly PermissionKey Dispatch = new("runners.dispatch");

    public static ModuleAuthorizationManifest Manifest { get; } = new(
        Module,
        [
            new(Read, "List runners (servers) and read their status", RoleSet.Everyone),
            new(Metrics, "Read runner metrics", RoleSet.Administrators),
            new(Enroll, "Create runner enrollment tokens", RoleSet.Administrators),
            new(Revoke, "Revoke a runner", RoleSet.Administrators, RequiresStepUpByDefault: true),
            new(VcsRead, "Read repositories on a server: branches, log, diff, status", RoleSet.Administrators),
            new(VcsWrite, "Pull, commit and check out on a server repository", RoleSet.Administrators),
            new(VcsRollback, "Roll back or undo history on a server repository", RoleSet.Administrators),
            new(FilesRead, "Browse project workspaces on a runner", RoleSet.Administrators),
            new(DockerRead, "List project containers on a runner", RoleSet.Administrators),
            new(Dispatch, "Run a tool on a runner directly", RoleSet.Owner),
        ],
        []);
}
