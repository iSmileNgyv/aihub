using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.Tasks.Contracts;

public static class TaskPermissions
{
    public const string Module = "tasks";
    public const string Resource = "task";
    public const string ProjectResource = "project";

    public static readonly PermissionKey Read = new("tasks.read");
    public static readonly PermissionKey ReadFiles = new("tasks.read_files");
    public static readonly PermissionKey Create = new("tasks.create");
    public static readonly PermissionKey Preview = new("tasks.preview");
    public static readonly PermissionKey RunProject = new("tasks.project.run");
    public static readonly PermissionKey OperateOthers = new("tasks.operate_others");
    public static readonly PermissionKey Input = new("tasks.input");
    public static readonly PermissionKey Cancel = new("tasks.cancel");
    public static readonly PermissionKey Resume = new("tasks.resume");

    public static ModuleAuthorizationManifest Manifest { get; } = new(Module,
        [
            new(Read, "Read tasks and events", RoleSet.Everyone),
            new(ReadFiles, "Read task files, diffs and tests", RoleSet.Everyone),
            new(Create, "Create tasks", RoleSet.Collaborators),
            new(Preview, "Open task previews in readable projects", RoleSet.Administrators),
            new(RunProject, "Run agent tasks in a readable project without editing project settings", RoleSet.Administrators),
            new(OperateOthers, "Legacy task permission (no effect)", RoleSet.None),
            new(Input, "Send input to tasks", RoleSet.Collaborators),
            new(Cancel, "Cancel tasks", RoleSet.Collaborators),
            new(Resume, "Resume tasks", RoleSet.Collaborators),
        ],
        [
            new(Resource, "viewer", [Read]),
            new(Resource, "file_reader", [ReadFiles]),
            new(Resource, "operator", [Read, ReadFiles, Input, Cancel, Resume]),
        ]);
}
