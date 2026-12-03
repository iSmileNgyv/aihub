using System.Text.Json;
using System.Text.Json.Nodes;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Runners.Contracts;
using Microsoft.Extensions.Options;
using Npgsql;

namespace AiHub.Modules.Repos.Vcs;

internal sealed class ReposOptions
{
    public const string SectionName = "Repos";

    /// <summary>How long one <c>vcs.*</c> station tool may take.</summary>
    public int ToolTimeoutSeconds { get; set; } = 120;
}

/// <summary>A project's repository on its server: where it is and which engine it uses.</summary>
internal sealed record RepoRef(string TenantId, string ProjectId, string Name, string RunnerId, string WorktreeId, IVcsEngine Engine);

/// <summary>Finds the repository of a project (the repo id of the API is the project id).</summary>
internal sealed class RepoDirectory(IProjectDirectory projects)
{
    public async Task<RepoRef> ResolveAsync(string tenantId, string projectId, string? runnerId, CancellationToken ct)
    {
        var info = await projects.GetAsync(tenantId, projectId, ct);
        if (info is null || !info.Ready || (runnerId is not null && info.RunnerId != runnerId))
        {
            throw Problems.NotFound("Repository not found");
        }

        return new RepoRef(tenantId, info.Id, info.Name, info.RunnerId, info.WorktreeId, VcsEngines.For(info.VcsEngine));
    }
}

/// <summary>Serializes worktree operations across the API and worker roles.</summary>
internal sealed class RepoLocks(NpgsqlDataSource dataSource)
{
    public async Task<T> RunAsync<T>(RepoRef repo, Func<Task<T>> work, CancellationToken ct)
    {
        await using var connection = await dataSource.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await using var command = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@project, 0))", connection, transaction);
        command.Parameters.AddWithValue("project", $"repos:worktree:{repo.ProjectId}");
        await command.ExecuteNonQueryAsync(ct);
        return await work();
    }

    public Task RunAsync(RepoRef repo, Func<Task> work, CancellationToken ct) =>
        RunAsync<bool>(repo, async () => { await work(); return true; }, ct);
}

/// <summary>Runs <c>vcs.*</c> station tools on the project's work tree and turns engine errors into problems.</summary>
internal sealed class StationVcs(IRunnerJobDispatcher dispatcher, IOptions<ReposOptions> options, IProjectRepositoryRemote remote)
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<JsonElement> CallAsync(RepoRef repo, string tool, object? input = null, CancellationToken ct = default)
    {
        var node = input is null ? new JsonObject() : JsonSerializer.SerializeToNode(input, Json)!.AsObject();
        node["worktree_id"] = repo.WorktreeId;
        var timeout = TimeSpan.FromSeconds(options.Value.ToolTimeoutSeconds);
        var job = await dispatcher.DispatchAsync(
            new RunnerJobRequest(repo.TenantId, repo.RunnerId, tool, JsonSerializer.SerializeToElement(node, Json), Timeout: timeout), ct);
        job = await dispatcher.WaitAsync(repo.TenantId, job.Id, timeout + TimeSpan.FromSeconds(30), ct);
        if (job.Status != RunnerJobStatus.Succeeded)
        {
            throw VcsProblems.From(repo.Engine, job.Error?.Code ?? job.Status.ToString().ToLowerInvariant(), job.Error?.Message);
        }

        return job.Output ?? default;
    }

    public async Task FetchAsync(RepoRef repo, CancellationToken ct)
    {
        var result = await RemoteAsync(repo, new(RepositoryRemoteOperation.Fetch), ct);
        if (result is null)
        {
            await CallAsync(repo, "vcs.fetch", ct: ct);
            return;
        }

        EnsureSucceeded(repo, result);
    }

    public async Task PushAsync(RepoRef repo, string? branch, CancellationToken ct)
    {
        var before = await CallAsync(repo, "vcs.status", ct: ct);
        var current = CurrentBranch(repo, before);
        var result = await RemoteAsync(repo, new(RepositoryRemoteOperation.Push, branch ?? current), ct);
        if (result is null)
        {
            await CallAsync(repo, "vcs.push", new { branch }, ct);
            return;
        }

        EnsureSucceeded(repo, result);
    }

    public async Task<JsonElement> PullAsync(RepoRef repo, string? branch, bool rebase, bool keepConflicts, CancellationToken ct)
    {
        var before = await CallAsync(repo, "vcs.status", ct: ct);
        var current = CurrentBranch(repo, before);
        var operation = repo.Engine.Name == VcsEngineNames.ChronoVcs ? RepositoryRemoteOperation.Pull : RepositoryRemoteOperation.Fetch;
        var result = await RemoteAsync(repo, new(operation), ct);
        if (result is null)
        {
            return await CallAsync(repo, "vcs.pull", new { branch, rebase, keep_conflicts = keepConflicts }, ct);
        }

        if (operation == RepositoryRemoteOperation.Pull)
        {
            if (result.ErrorCode == "repository_command_failed" && await FinishConflictAsync(repo, keepConflicts, ct) is { } conflict)
            {
                return conflict;
            }
            EnsureSucceeded(repo, result);
            return await PullResultAsync(repo, before, ct);
        }

        EnsureSucceeded(repo, result);
        branch ??= current;
        var target = "origin/" + branch;
        var branches = await CallAsync(repo, "vcs.branches", ct: ct);
        if (!branches.GetProperty("branches").EnumerateArray().Any(x => Flag(x, "remote") && Str(x, "name") == target))
        {
            return JsonSerializer.SerializeToElement(new { status = "up_to_date", commit = Str(before, "head"), conflicts = Array.Empty<string>() });
        }

        if (rebase)
        {
            var rebased = (await RemoteAsync(repo, new(RepositoryRemoteOperation.Rebase, branch), ct))!;
            if (rebased.ErrorCode == "repository_command_failed" && await FinishConflictAsync(repo, keepConflicts: false, ct) is { } conflict)
            {
                return conflict;
            }
            EnsureSucceeded(repo, rebased);
        }
        else
        {
            var merged = await CallAsync(repo, "vcs.merge", new { branch = target, keep_conflicts = keepConflicts }, ct);
            if (Str(merged, "status") == "conflict")
            {
                return merged;
            }
        }

        return await PullResultAsync(repo, before, ct);
    }

    public async Task<IReadOnlyList<string>> ReleasesAsync(RepoRef repo, CancellationToken ct)
    {
        var result = await RemoteAsync(repo, new(RepositoryRemoteOperation.ListReleases), ct);
        if (result is null)
        {
            return [];
        }
        EnsureSucceeded(repo, result);
        return result.Releases ?? [];
    }

    public async Task CreateReleaseAsync(RepoRef repo, string version, string? reference, string? message, bool delete, CancellationToken ct)
    {
        if (reference is not null || delete)
        {
            throw VcsProblems.From(repo.Engine, "unsupported", "ChronoVCS releases are snapshots of the server's default branch.");
        }

        var result = await RemoteAsync(repo, new(RepositoryRemoteOperation.CreateRelease, Version: version, Message: message), ct)
            ?? new RepositoryRemoteResult("unsupported");
        EnsureSucceeded(repo, result);
    }

    private Task<RepositoryRemoteResult?> RemoteAsync(RepoRef repo, RepositoryRemoteRequest request, CancellationToken ct) =>
        remote.RunAsync(repo.TenantId, repo.ProjectId, request, ct);

    private async Task<JsonElement?> FinishConflictAsync(RepoRef repo, bool keepConflicts, CancellationToken ct)
    {
        var state = await CallAsync(repo, "vcs.status", ct: ct);
        if (!state.TryGetProperty("merge", out var merge) || merge.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (!keepConflicts)
        {
            await CallAsync(repo, "vcs.merge.abort", ct: ct);
        }
        return JsonSerializer.SerializeToElement(new { status = "conflict", commit = (string?)null, conflicts = merge.GetProperty("conflicts") });
    }

    private async Task<JsonElement> PullResultAsync(RepoRef repo, JsonElement before, CancellationToken ct)
    {
        var state = await CallAsync(repo, "vcs.status", ct: ct);
        var head = Str(state, "head");
        return JsonSerializer.SerializeToElement(new { status = head == Str(before, "head") ? "up_to_date" : "updated", commit = head, conflicts = Array.Empty<string>() });
    }

    private static string CurrentBranch(RepoRef repo, JsonElement status) =>
        !Flag(status, "detached") && Str(status, "branch") is { } branch ? branch
            : throw VcsProblems.From(repo.Engine, VcsProblems.DetachedHead, null);

    private static void EnsureSucceeded(RepoRef repo, RepositoryRemoteResult result)
    {
        if (result.ErrorCode is { } code)
        {
            throw VcsProblems.From(repo.Engine, code, null);
        }
    }

    public static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    public static int Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? value.GetInt32()
            : 0;

    public static bool Flag(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
