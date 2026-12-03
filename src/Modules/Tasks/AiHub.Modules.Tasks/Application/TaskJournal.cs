using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using AiHub.BuildingBlocks.Ids;
using AiHub.Modules.Approvals.Contracts;
using AiHub.Modules.Tasks.Domain;
using AiHub.Modules.Tasks.Infrastructure.Persistence;

namespace AiHub.Modules.Tasks.Application;

internal sealed class TaskJournal(TasksDbContext db, IPrefixedIdGenerator ids)
{
    public void Append<T>(TaskSaga task, DateTimeOffset now, string kind, string actor, T data,
        ApprovalSnapshot? approval = null) => db.Events.Add(new TaskEventRow
    {
        TaskId = task.Id,
        Id = ids.Create("evt"),
        Seq = ++task.Sequence,
        At = now,
        Kind = kind,
        Actor = actor,
        Data = JsonSerializer.Serialize(data, TaskWire.Json),
        Approval = approval is null ? null : JsonSerializer.Serialize(approval, TaskWire.Json),
    });

    public async Task RecordFileAsync(TaskSaga task, DateTimeOffset now, TaskFileRow file, CancellationToken ct)
    {
        // A resumed run can replay the same deterministic change.
        if (await db.Files.FindAsync([file.TaskId, file.Path], ct) is null)
        {
            db.Files.Add(file);
        }

        Append(task, now, TaskEvents.FileChange, TaskEvents.Agent,
            new FileChangeData(file.Path, file.OldPath, file.Change, file.Additions, file.Deletions));
    }

    /// <summary>Replaces the task's changed files with the latest measurement (the agent may run more than once).</summary>
    public async Task ReplaceFilesAsync(TaskSaga task, DateTimeOffset now, IEnumerable<TaskFileRow> files, CancellationToken ct)
    {
        db.Files.RemoveRange(await db.Files.Where(row => row.TaskId == task.Id).ToListAsync(ct));
        foreach (var file in files)
        {
            db.Files.Add(file);
            Append(task, now, TaskEvents.FileChange, TaskEvents.Agent,
                new FileChangeData(file.Path, file.OldPath, file.Change, file.Additions, file.Deletions));
        }
    }

    public void RecordTest(TaskSaga task, Func<string, object> createData)
    {
        var id = ids.Create("tst");
        db.Tests.Add(new TaskTestRow { TaskId = task.Id, Id = id, Data = JsonSerializer.Serialize(createData(id), TaskWire.Json) });
    }
}
