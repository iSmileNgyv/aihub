using AiHub.BuildingBlocks.Authorization;

namespace AiHub.Modules.WorkItems.Contracts;

/// <summary>Permissions of the work item board, sprints, personal spaces/statuses and the inbox (see AUTHZ.md).</summary>
public static class WorkItemPermissions
{
    public const string Module = "work_items";
    public const string WorkItemResource = "work_item";
    public const string SprintResource = "sprint";

    public static readonly PermissionKey Read = new("work_items.read");
    public static readonly PermissionKey Write = new("work_items.write");
    public static readonly PermissionKey AssignAgent = new("work_items.assign_agent");
    public static readonly PermissionKey SprintsRead = new("sprints.read");
    public static readonly PermissionKey SprintsManage = new("sprints.manage");
    public static readonly PermissionKey SpacesSelf = new("spaces.self");
    public static readonly PermissionKey PromptTemplatesSelf = new("prompt_templates.self");
    public static readonly PermissionKey InboxSelf = new("inbox.self");

    public static IReadOnlyList<ModuleAuthorizationManifest> Manifests { get; } =
    [
        new(Module,
            [
                new(Read, "Read work items and comments", RoleSet.Everyone),
                new(Write, "Create, change and delete work items, write comments", RoleSet.Collaborators),
                new(AssignAgent, "Give a work item to an agent (creates a task)", RoleSet.Collaborators),
            ],
            [
                new(WorkItemResource, "viewer", [Read]),
                new(WorkItemResource, "editor", [Read, Write]),
            ]),
        new("sprints",
            [
                new(SprintsRead, "Read sprints", RoleSet.Everyone),
                new(SprintsManage, "Create, change, start, close and delete sprints", RoleSet.Collaborators),
            ],
            [
                new(SprintResource, "viewer", [SprintsRead]),
                new(SprintResource, "editor", [SprintsRead, SprintsManage]),
            ]),
        new("spaces", [new(SpacesSelf, "Manage own spaces and work item statuses", RoleSet.Everyone)], []),
        new("prompt_templates", [new(PromptTemplatesSelf, "Manage own prompt templates", RoleSet.Everyone)], []),
        new("inbox", [new(InboxSelf, "Read and answer own inbox suggestions", RoleSet.Everyone)], []),
    ];
}
