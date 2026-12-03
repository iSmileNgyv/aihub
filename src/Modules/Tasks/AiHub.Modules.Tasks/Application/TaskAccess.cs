using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Tasks.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Tasks.Application;

internal sealed class TaskAccess(ICurrentTenant tenant, ICurrentUser user, TasksDbContext db) : ITaskOwnership
{
    public async Task<Subject> CallerAsync(CancellationToken ct) =>
        Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);

    public async Task<TaskSaga> GetAsync(string id, CancellationToken ct) =>
        await GetAsync(await CallerAsync(ct), id, ct);

    public async Task<TaskSaga> GetAsync(Subject caller, string id, CancellationToken ct) =>
        await OwnedBy(db, caller).SingleOrDefaultAsync(task => task.Id == id, ct)
        ?? throw Problems.NotFound("Task not found");

    internal static IQueryable<TaskSaga> OwnedBy(TasksDbContext db, Subject caller) =>
        db.Tasks.AsNoTracking().Where(task => task.TenantId == caller.TenantId && task.UserId == caller.Id);

    public Task<bool> IsOwnerAsync(Subject caller, string taskId, CancellationToken ct) =>
        caller.Kind == SubjectKind.User ? OwnedBy(db, caller).AnyAsync(task => task.Id == taskId, ct) : Task.FromResult(false);

    public Task<string[]> OwnedIdsAsync(Subject caller, string[] taskIds, CancellationToken ct) =>
        caller.Kind == SubjectKind.User && taskIds.Length > 0
            ? OwnedBy(db, caller).Where(task => taskIds.Contains(task.Id)).Select(task => task.Id).ToArrayAsync(ct)
            : Task.FromResult(Array.Empty<string>());

    public static async Task<bool> CanRunProjectAsync(IAuthorizer auth, Subject caller, ResourceRef project, CancellationToken ct) =>
        await auth.CanAsync(caller, TaskPermissions.RunProject, project, ct)
        && await auth.CanAsync(caller, ProjectPermissions.Read, project, ct);
}
