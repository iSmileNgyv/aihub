using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Runners.Contracts;

namespace AiHub.Modules.Projects.Runtime;

internal sealed record RuntimeStation(string Id, string? ProjectId, long? MemTotalBytes = null, long? MemUsedBytes = null);

internal sealed class RuntimePlacement(IManagedVpsTools vps, StationClient station, RuntimeTransfers transfers, IPluginWorkspacePaths? plugins = null)
{
    public async Task<RuntimeStation> ResolveAsync(ProjectRow row, CancellationToken ct)
    {
        if (row.VpsId is null)
            return new RuntimeStation(row.RunnerId, null);

        var target = await vps.FindAsync(row.TenantId, row.Id, row.RunnerId, ct);
        if (target is not { PlatformRunner: true, Ready: true, RunnerId: { } runner })
            throw Problems.Conflict("vps_unavailable", "The project's VPS station is unavailable");

        return new RuntimeStation(runner, row.Id, target.MemTotalBytes, target.MemUsedBytes);
    }

    public async Task SyncAsync(ProjectRow row, RuntimeStation target, CancellationToken ct)
    {
        // Plugin-declared paths travel even when git ignores them; only changed files are sent after the first sync.
        var tracked = plugins is null ? [] : await plugins.GetTrackedPathsAsync(row.TenantId, row.Id, ct);
        try
        {
            _ = await TransferAsync(row, target, row.Id, live: false, delta: false, ct, trackedPaths: tracked, full: false);
        }
        catch (StationException ex) when (ex.Code == "tracked_baseline_missing")
        {
            _ = await TransferAsync(row, target, row.Id, live: false, delta: false, ct, trackedPaths: tracked, full: true);
        }
    }

    public Task<JsonElement> MirrorTaskAsync(ProjectRow row, RuntimeStation target, string workspace, bool delta, CancellationToken ct,
        Func<JsonElement, Task>? approve = null) =>
        TransferAsync(row, target, workspace, live: true, delta, ct, approve);

    private Task<JsonElement> TransferAsync(ProjectRow row, RuntimeStation target, string workspace, bool live, bool delta, CancellationToken ct,
        Func<JsonElement, Task>? approve = null, IReadOnlyList<string>? trackedPaths = null, bool full = false) =>
        transfers.UseAsync(async transfer =>
        {
            var limit = delta ? TimeSpan.FromSeconds(30) : TimeSpan.FromMinutes(5);
            var (_, source) = await station.RunAsync(row.TenantId, row.RunnerId, "runtime.archive.pack",
                new { worktree_id = workspace, live, delta, tracked_paths = trackedPaths ?? [], full }, limit,
                new Dictionary<string, string> { ["archive_key"] = transfer.WriteKey }, pinned: true, ct: ct);
            if (delta && source.TryGetProperty("changed", out var changed) && changed.ValueKind == JsonValueKind.False)
                return default;

            if (approve is not null)
            {
                if (!source.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
                    throw new StationException("preview_manifest_missing", "Update the source station before syncing this preview.");
                await approve(changes);
            }

            var (_, result) = await station.RunAsync(row.TenantId, target.Id, "runtime.archive.sync", new { worktree_id = workspace, delta },
                limit, new Dictionary<string, string> { ["archive_key"] = transfer.ReadKey }, ct: ct, managedProjectId: target.ProjectId);
            if (trackedPaths is { Count: > 0 })
                await station.RunAsync(row.TenantId, row.RunnerId, "runtime.archive.commit", new { worktree_id = workspace }, pinned: true, ct: ct);
            return result;
        });

    public async Task CommitTaskMirrorAsync(ProjectRow row, string workspace, CancellationToken ct) =>
        _ = await station.RunAsync(row.TenantId, row.RunnerId, "runtime.archive.commit", new { worktree_id = workspace }, pinned: true, ct: ct);

    public static async Task<bool> AllowsNativeAsync(ProjectRow row, IRunnerDirectory runners, CancellationToken ct) =>
        row.VpsId is not null ||
        (await runners.ListAsync(row.TenantId, ct)).Any(x => x.Id == row.RunnerId && !x.PlatformManaged);
}
