using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Repos.Tests;

public sealed class ReposKestrelFactory : AiHubApiFactory
{
    public RecordingFollowUps FollowUps { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Projects:AllowLocalSources", "true");
        builder.UseSetting("Projects:PollSeconds", "1");
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<ITaskFollowUps>(FollowUps);
            services.AddSingleton<ITaskOwnership>(FollowUps);
        });
    }
}

/// <summary>Stands in for the Tasks module: records review notes and serves a failing test check on demand.</summary>
public sealed class RecordingFollowUps : ITaskFollowUps, ITaskOwnership
{
    internal string? Owner { get; set; }

    public Task<bool> IsOwnerAsync(Subject caller, string taskId, CancellationToken ct) =>
        Task.FromResult(caller.Id == Owner && taskId is "tsk_E2E1" or "tsk_E2E2");

    public Task<string[]> OwnedIdsAsync(Subject caller, string[] taskIds, CancellationToken ct) =>
        Task.FromResult(caller.Id == Owner ? taskIds.Where(id => id is "tsk_E2E1" or "tsk_E2E2").ToArray() : []);

    public List<(string TaskId, string Content)> Sent { get; } = [];

    public Task SendAsync(Subject caller, string taskId, string content, CancellationToken cancellationToken)
    {
        Sent.Add((taskId, content));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TaskCheck>> ChecksAsync(string tenantId, string taskId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TaskCheck>>([new TaskCheck("tests", "passed", "3 passed")]);
}

/// <summary>
/// The git engine for real: native station, a fixture repository with a local bare remote. An agent task branch becomes an automatic
/// pull request, a conflict on main blocks the merge, the conflict is resolved and the pull request merged; a moved remote rejects a
/// push with the <c>non_fast_forward</c> banner data. Runs only with <c>AIHUB_STATION_BIN</c> set to the built station binary.
/// </summary>
public sealed class GitReposE2eTests(ReposKestrelFactory factory) : IClassFixture<ReposKestrelFactory>
{
    [Fact]
    public async Task Agent_task_becomes_a_pull_request_that_conflicts_gets_resolved_and_merges()
    {
        var binary = Environment.GetEnvironmentVariable("AIHUB_STATION_BIN");
        if (string.IsNullOrEmpty(binary) || !File.Exists(binary))
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "aihub-repos-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "station");
        Directory.CreateDirectory(Path.Combine(state, "workspaces"));
        await File.WriteAllTextAsync(Path.Combine(state, "station.json"), """{"workspaces_dir":"workspaces"}""");
        var bare = await CreateFixtureAsync(root);

        factory.UseKestrel(0);
        factory.StartServer();
        var hub = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/').Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        factory.FollowUps.Owner = owner.Subject;
        var tenant = workspace.TenantId;
        await ShAsync(binary, ["--state-dir", state, "enroll", "--hub", hub, "--token", await TokenAsync(owner, tenant)], root);
        using var station = Process.Start(new ProcessStartInfo(binary, ["--state-dir", state, "run"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            var runnerId = await PollAsync(30, async () =>
            {
                var (_, runners) = await owner.GetAsync("/api/v1/runners", tenant);
                var online = runners.EnumerateArray().FirstOrDefault(x => x.TryGetProperty("status", out var s) && s.GetString() == "online");
                return online.ValueKind == JsonValueKind.Object ? online.GetProperty("id").GetString() : null;
            });
            var (created, project) = await owner.CallAsync(HttpMethod.Post, "/api/v1/projects",
                new { name = "repos-fixture", engine = "git", server_id = runnerId, source = new { kind = "git", url = "file://" + bare } }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, created);
            var id = project.GetProperty("id").GetString()!;
            await PollAsync(90, async () =>
            {
                var (_, detection) = await owner.GetAsync($"/api/v1/projects/{id}/detection", tenant);
                return detection.GetProperty("status").GetString() is "done" or "needs_input" or "failed" ? "ready" : null;
            });
            var work = Path.Combine(state, "workspaces", id);
            var repo = $"/api/v1/runners/{runnerId}/vcs/repos/{id}";
            await ShAsync("git", ["config", "user.name", "Human"], work);
            await ShAsync("git", ["config", "user.email", "human@example.com"], work);

            // The repository shows up on its server, with its status.
            var (_, repos) = await owner.GetAsync($"/api/v1/runners/{runnerId}/vcs/repos", tenant);
            Assert.Equal(id, repos[0].GetProperty("id").GetString());
            var (_, status) = await owner.GetAsync($"{repo}/status", tenant);
            Assert.Equal("main", status.GetProperty("branch").GetString());

            // 1. The agent's task: its own branch, one commit, a pull request opened automatically.
            using (var scope = factory.Services.CreateScope())
            {
                var branches = scope.ServiceProvider.GetRequiredService<ITaskBranches>();
                var draft = Path.Combine(work, "draft.txt");
                await File.WriteAllTextAsync(draft, "Local draft");
                var info = await branches.BeginAsync(tenant, id, "tsk_E2E1", CancellationToken.None);
                var taskWork = Path.Combine(state, "workspaces", info.WorktreeId!);
                Assert.True(File.Exists(draft));
                Assert.False(File.Exists(Path.Combine(taskWork, "draft.txt")));
                Assert.Equal(("task/tsk_E2E1", "main"), (info.Branch, info.BaseBranch));
                await File.WriteAllTextAsync(Path.Combine(taskWork, "a.txt"), "one\nagent\nthree\n");
                await File.WriteAllTextAsync(Path.Combine(taskWork, "agent.txt"), "made by the agent\n");
                Directory.CreateDirectory(Path.Combine(taskWork, ".aihub"));
                await File.WriteAllTextAsync(Path.Combine(taskWork, ".aihub", "live-sync.next.json"), "{}");
                await ShAsync("git", ["add", "-f", ".aihub/live-sync.next.json"], taskWork);
                var submitted = await branches.SubmitAsync(new TaskSubmission(tenant, id, "tsk_E2E1", "Add the agent line", "Please add a line", "agt_1", "Coder"), CancellationToken.None);
                Assert.True(submitted.Changed);
                Assert.Equal(1, submitted.Number);
                var otherTask = await branches.BeginAsync(tenant, id, "tsk_parallel", CancellationToken.None);
                Assert.NotEqual(info.WorktreeId, otherTask.WorktreeId);
                Assert.False(File.Exists(Path.Combine(state, "workspaces", otherTask.WorktreeId!, "agent.txt")));
                await branches.DiscardAsync(tenant, id, "tsk_parallel", CancellationToken.None);
            }

            var (_, preview) = await owner.GetAsync($"/api/v1/projects/{id}/runtime", tenant);
            Assert.Equal("main", preview.GetProperty("preview_ref").GetString());
            Assert.Null(preview.GetProperty("following_task_id").GetString());
            var (_, prs) = await owner.GetAsync($"/api/v1/projects/{id}/pull-requests?state=open", tenant);
            var pr = prs.GetProperty("items")[0];
            var prId = pr.GetProperty("id").GetString()!;
            Assert.Equal("agent", pr.GetProperty("opened_by").GetProperty("type").GetString());
            Assert.True(pr.GetProperty("opened_automatically").GetBoolean());
            Assert.Equal("tsk_E2E1", pr.GetProperty("task_id").GetString());
            Assert.Equal(["merge", "squash", "rebase"], pr.GetProperty("allowed_merge_methods").EnumerateArray().Select(x => x.GetString()));
            var (_, files) = await owner.GetAsync($"{repo}/commits?branch=task/tsk_E2E1&limit=5", tenant);
            var taskCommit = files.GetProperty("items")[0];
            Assert.Equal("Apply AI task changes", taskCommit.GetProperty("message").GetString());
            var (_, shown) = await owner.GetAsync($"{repo}/commits/{taskCommit.GetProperty("id").GetString()}", tenant);
            Assert.Contains(shown.GetProperty("files").EnumerateArray(), file => file.GetProperty("path").GetString() == "agent.txt");
            Assert.DoesNotContain(shown.GetProperty("files").EnumerateArray(), file =>
                file.GetProperty("path").GetString()!.StartsWith(".aihub/", StringComparison.Ordinal));

            // 2. The base draft remains in place. Create a conflicting commit there.
            Assert.Equal("Local draft", await File.ReadAllTextAsync(Path.Combine(work, "draft.txt")));
            File.Delete(Path.Combine(work, "draft.txt"));
            await File.WriteAllTextAsync(Path.Combine(work, "a.txt"), "one\nhuman\nthree\n");
            var (committed, _) = await owner.CallAsync(HttpMethod.Post, $"{repo}/commits", new { message = "Human edit" }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Created, committed);
            var (_, detail) = await owner.GetAsync($"/api/v1/pull-requests/{prId}", tenant);
            Assert.False(detail.GetProperty("mergeable").GetBoolean());
            Assert.Equal("a.txt", detail.GetProperty("conflicts")[0].GetProperty("path").GetString());
            Assert.Equal("text", detail.GetProperty("conflicts")[0].GetProperty("kind").GetString());
            var (blocked, problem) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/pull-requests/{prId}/merge", new { method = "merge" }, tenant);
            Assert.Equal(HttpStatusCode.Conflict, blocked);
            Assert.Equal("merge_conflict", problem.GetProperty("code").GetString());
            var (badMethod, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/pull-requests/{prId}/merge", new { method = "fast_forward" }, tenant);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, badMethod);

            // 3. Resolve on the pull request branch (main is merged into it), then merge.
            var (_, conflicted) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync", new { action = "pull", branch = "task/tsk_E2E1" }, tenant, Guid.NewGuid().ToString());
            Assert.Equal("conflicted", conflicted.GetProperty("status").GetString());
            Assert.Equal("a.txt", conflicted.GetProperty("conflicts")[0].GetProperty("path").GetString());
            var (_, resolved) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync/resolve?branch=task/tsk_E2E1",
                new { resolutions = new[] { new { path = "a.txt", strategy = "manual", content = "one\nhuman and agent\nthree\n" } } }, tenant);
            Assert.Empty(resolved.GetProperty("conflicts").EnumerateArray());
            var (_, ready) = await owner.GetAsync($"/api/v1/pull-requests/{prId}", tenant);
            Assert.True(ready.GetProperty("mergeable").GetBoolean(), ready.ToString());
            var localConfig = Path.Combine(work, "aihub.yaml");
            await File.WriteAllTextAsync(localConfig, "local: true\n");
            await File.AppendAllTextAsync(Path.Combine(work, ".gitignore"), "\nlocal-cache/\n");
            var beforeMerge = await ShAsync("git", ["status", "--porcelain"], work);
            var (merged, mergedBody) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/pull-requests/{prId}/merge", new { method = "squash" }, tenant);
            Assert.True(merged == HttpStatusCode.OK, mergedBody.ToString());
            Assert.Equal("merged", mergedBody.GetProperty("state").GetString());
            Assert.Equal("squash", mergedBody.GetProperty("merged_method").GetString());
            Assert.Equal("one\nhuman and agent\nthree\n", await File.ReadAllTextAsync(Path.Combine(work, "a.txt")));
            Assert.True(File.Exists(Path.Combine(work, "agent.txt")));
            Assert.Equal("local: true\n", await File.ReadAllTextAsync(localConfig));
            Assert.Equal(beforeMerge, await ShAsync("git", ["status", "--porcelain"], work));

            File.Delete(localConfig);
            await ShAsync("git", ["restore", "--", ".gitignore"], work);

            // 4. Review notes go back to the agent's task.
            using (var scope = factory.Services.CreateScope())
            {
                var branches = scope.ServiceProvider.GetRequiredService<ITaskBranches>();
                var task = await branches.BeginAsync(tenant, id, "tsk_E2E2", CancellationToken.None);
                await File.WriteAllTextAsync(Path.Combine(state, "workspaces", task.WorktreeId!, "second.txt"), "2\n");
                await branches.SubmitAsync(new TaskSubmission(tenant, id, "tsk_E2E2", "Second change", null, "agt_1", "Coder"), CancellationToken.None);
            }

            var (_, second) = await owner.GetAsync($"/api/v1/projects/{id}/pull-requests?state=open", tenant);
            var secondId = second.GetProperty("items")[0].GetProperty("id").GetString()!;
            var (asked, asking) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/pull-requests/{secondId}/request-changes", new { comment = "Rename it" }, tenant);
            Assert.True(asked == HttpStatusCode.OK, asking.ToString());
            Assert.True(asking.GetProperty("changes_requested").GetBoolean());
            Assert.Equal(("tsk_E2E2", "Rename it"), factory.FollowUps.Sent.Single());

            // Cancelling keeps the task branch and releases the preview.
            using (var scope = factory.Services.CreateScope())
            {
                var branches = scope.ServiceProvider.GetRequiredService<ITaskBranches>();
                await branches.ReleaseAsync(tenant, id, "tsk_E2E2", CancellationToken.None);
            }
            var (_, afterCancel) = await owner.GetAsync($"/api/v1/projects/{id}/runtime", tenant);
            Assert.Equal("main", afterCancel.GetProperty("preview_ref").GetString());
            Assert.Null(afterCancel.GetProperty("following_task_id").GetString());

            // 5. Push after the remote moved: the banner data of non_fast_forward.
            var other = Path.Combine(root, "other");
            await ShAsync("git", ["clone", "-q", bare, other], root);
            await File.WriteAllTextAsync(Path.Combine(other, "remote.txt"), "x\n");
            await ShAsync("git", ["add", "."], other);
            await ShAsync("git", ["-c", "user.name=o", "-c", "user.email=o@o", "commit", "-q", "-m", "remote moved"], other);
            await ShAsync("git", ["push", "-q"], other);
            var (rejected, rejection) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync", new { action = "push" }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Conflict, rejected);
            Assert.Equal("non_fast_forward", rejection.GetProperty("code").GetString());
            Assert.Contains(rejection.GetProperty("actions").EnumerateArray(), a => a.GetProperty("href").GetString() == "#rebase");
            var (_, pulled) = await owner.CallAsync(HttpMethod.Post, $"{repo}/pull", new { }, tenant);
            Assert.Equal("updated", pulled.GetProperty("status").GetString());
            var (pushed, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync", new { action = "push" }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, pushed);

            // 6. Human errors: dirty checkout, a stuck index lock, a detached head.
            await File.WriteAllTextAsync(Path.Combine(work, "second.txt"), "in the way\n");
            var (dirty, dirtyProblem) = await owner.CallAsync(HttpMethod.Post, $"{repo}/checkout", new { @ref = "task/tsk_E2E2" }, tenant);
            Assert.Equal(HttpStatusCode.Conflict, dirty);
            Assert.Equal("dirty_checkout", dirtyProblem.GetProperty("code").GetString());
            var (stashed, _) = await owner.CallAsync(HttpMethod.Post, $"{repo}/stash", new { action = "push" }, tenant);
            Assert.Equal(HttpStatusCode.OK, stashed);
            await File.WriteAllTextAsync(Path.Combine(work, "b.txt"), "b\n");
            await File.WriteAllTextAsync(Path.Combine(work, ".git", "index.lock"), string.Empty);
            var (locked, lockProblem) = await owner.CallAsync(HttpMethod.Post, $"{repo}/commits", new { message = "locked" }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Conflict, locked);
            Assert.Equal("index_locked", lockProblem.GetProperty("code").GetString());
            var (unlocked, _) = await owner.CallAsync(HttpMethod.Post, $"{repo}/unlock", null, tenant);
            Assert.Equal(HttpStatusCode.OK, unlocked);
            var (afterUnlock, _) = await owner.CallAsync(HttpMethod.Post, $"{repo}/commits", new { message = "after unlock" }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Created, afterUnlock);
            var (_, log) = await owner.GetAsync($"{repo}/commits?branch=main&limit=1", tenant);
            var head = log.GetProperty("items")[0].GetProperty("id").GetString()!;
            await owner.CallAsync(HttpMethod.Post, $"{repo}/checkout", new { @ref = head }, tenant);
            var (detached, detachedProblem) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{id}/sync", new { action = "push" }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Conflict, detached);
            Assert.Equal("detached_head", detachedProblem.GetProperty("code").GetString());
            await owner.CallAsync(HttpMethod.Post, $"{repo}/checkout", new { @ref = "main" }, tenant);

            // 7. Undo: the reflog lists the HEAD moves and the last commit can be undone.
            var (_, reflog) = await owner.GetAsync($"{repo}/reflog?limit=5", tenant);
            var undoable = reflog.GetProperty("items").EnumerateArray().First(x => x.GetProperty("action").GetString() == "commit" && x.GetProperty("undoable").GetBoolean());
            var (undone, _) = await owner.CallAsync(HttpMethod.Post, $"{repo}/undo", new { entry_id = undoable.GetProperty("id").GetString() }, tenant);
            Assert.Equal(HttpStatusCode.OK, undone);
        }
        finally
        {
            station.Kill(entireProcessTree: true);
            await station.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> CreateFixtureAsync(string root)
    {
        var work = Path.Combine(root, "work");
        var bare = Path.Combine(root, "remote.git");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, "a.txt"), "one\ntwo\nthree\n");
        await File.WriteAllTextAsync(Path.Combine(work, ".gitignore"), "node_modules/\n");
        await File.WriteAllTextAsync(Path.Combine(work, "package.json"), """{"name":"fixture"}""");
        await ShAsync("git", ["init", "-q", "-b", "main"], work);
        await ShAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "add", "."], work);
        await ShAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init"], work);
        await ShAsync("git", ["clone", "-q", "--bare", work, bare], root);
        return bare;
    }

    private static async Task<string> TokenAsync(TestUser owner, string tenantId)
    {
        var (status, body) = await owner.CallAsync(HttpMethod.Post, "/api/v1/runners/enrollments", new { kind = "station", name = "Mac" }, tenantId);
        Assert.Equal(HttpStatusCode.Created, status);
        return body.GetProperty("enroll_token").GetString()!;
    }

    private static async Task<string> PollAsync(int seconds, Func<Task<string?>> probe)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (await probe() is { Length: > 0 } value)
            {
                return value;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("Condition was not met in time");
    }

    private static async Task<string> ShAsync(string file, string[] args, string directory)
    {
        var info = new ProcessStartInfo(file, args) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{Path.GetFileName(file)} failed: {await error}");
        return await output;
    }
}
