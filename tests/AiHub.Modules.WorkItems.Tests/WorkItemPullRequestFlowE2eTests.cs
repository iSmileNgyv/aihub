using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.WorkItems.Tests;

public sealed class WorkItemsKestrelFactory : AiHubApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Projects:AllowLocalSources", "true");
        builder.UseSetting("Projects:PollSeconds", "1");
        builder.UseSetting("WorkItems:ProgressInterval", "00:00:01");
    }
}

/// <summary>
/// A work item assigned to an agent follows the agent's pull request: started (task running) -> "Review" when the pull request opens
/// -> done when it is merged. The fake executor runs the task; the pull request is a real task branch in a local bare repository on a
/// native station. Runs only with <c>AIHUB_STATION_BIN</c> set to the built station binary.
/// </summary>
public sealed class WorkItemPullRequestFlowE2eTests(WorkItemsKestrelFactory factory) : IClassFixture<WorkItemsKestrelFactory>
{
    [Fact]
    public async Task Item_moves_to_review_when_the_agent_opens_a_pull_request_and_to_done_when_it_merges()
    {
        var binary = Environment.GetEnvironmentVariable("AIHUB_STATION_BIN");
        if (string.IsNullOrEmpty(binary) || !File.Exists(binary))
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "aihub-workitem-pr-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "station");
        Directory.CreateDirectory(Path.Combine(state, "workspaces"));
        await File.WriteAllTextAsync(Path.Combine(state, "station.json"), """{"workspaces_dir":"workspaces"}""");
        var bare = await CreateFixtureAsync(root);

        factory.UseKestrel(0);
        factory.StartServer();
        var hub = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/').Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        var ws = await Workspace.CreateAsync(factory);
        var owner = ws.Owner;
        var tenant = ws.TenantId;
        var (enrolled, enrollment) = await owner.CallAsync(HttpMethod.Post, "/api/v1/runners/enrollments", new { kind = "station", name = "Mac" }, tenant);
        Assert.Equal(HttpStatusCode.Created, enrolled);
        await ShAsync(binary, ["--state-dir", state, "enroll", "--hub", hub, "--token", enrollment.GetProperty("enroll_token").GetString()!], root);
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
                new { name = "work-item-fixture", engine = "git", server_id = runnerId, source = new { kind = "git", url = "file://" + bare } }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, created);
            var projectId = project.GetProperty("id").GetString()!;
            await PollAsync(90, async () =>
            {
                var (_, detection) = await owner.GetAsync($"/api/v1/projects/{projectId}/detection", tenant);
                return detection.GetProperty("status").GetString() is "done" or "needs_input" or "failed" ? "ready" : null;
            });
            var work = Path.Combine(state, "workspaces", projectId);
            await ShAsync("git", ["config", "user.name", "Human"], work);
            await ShAsync("git", ["config", "user.email", "human@example.com"], work);

            // The work item is assigned to an agent: the task starts and the item is in progress.
            var (agentStatus, agent) = await owner.CallAsync(HttpMethod.Post, "/api/v1/agents", new
            {
                name = "PR agent",
                instructions = "Use the deterministic executor.",
                engine = new { kind = "cli", provider = "codex", model = "test-model" },
                approval_policy = new { write = "auto" },
            }, tenant);
            Assert.Equal(HttpStatusCode.Created, agentStatus);
            var (itemStatus, item) = await owner.CallAsync(HttpMethod.Post, "/api/v1/work-items", new { title = "Ship it", status = "todo" }, tenant);
            Assert.Equal(HttpStatusCode.Created, itemStatus);
            var itemId = item.GetProperty("id").GetString()!;
            var (assigned, result) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/work-items/{itemId}/assign-agent", new { agent_id = agent.GetProperty("id").GetString() }, tenant);
            Assert.Equal(HttpStatusCode.Accepted, assigned);
            Assert.Equal("in_progress", result.GetProperty("work_item").GetProperty("status").GetString());
            var taskId = result.GetProperty("task").GetProperty("id").GetString()!;

            // The agent's branch becomes an open pull request: the item moves to Review.
            using (var scope = factory.Services.CreateScope())
            {
                var branches = scope.ServiceProvider.GetRequiredService<ITaskBranches>();
                var taskWork = await branches.BeginAsync(tenant, projectId, taskId, CancellationToken.None);
                await File.WriteAllTextAsync(Path.Combine(state, "workspaces", taskWork.WorktreeId!, "agent.txt"), "made by the agent\n");
                var submitted = await branches.SubmitAsync(new TaskSubmission(tenant, projectId, taskId, "Add agent.txt", "Done by the agent", "agt_1", "Coder"), CancellationToken.None);
                Assert.True(submitted.Changed);
            }

            var (_, prs) = await owner.GetAsync($"/api/v1/projects/{projectId}/pull-requests?state=open", tenant);
            var pr = prs.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("task_id").GetString() == taskId);
            var review = await WaitForItemAsync(ws, itemId, x => x.GetProperty("status").GetString() == "review");
            Assert.Equal(pr.GetProperty("id").GetString(), review.GetProperty("pull_request_id").GetString());

            // The pull request is merged: the item is done.
            var (merged, mergedPr) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/pull-requests/{pr.GetProperty("id").GetString()}/merge", new { method = "merge" }, tenant);
            Assert.True(merged == HttpStatusCode.OK, mergedPr.GetRawText());
            var done = await WaitForItemAsync(ws, itemId, x => x.GetProperty("status").GetString() == "done");
            Assert.Equal("done", done.GetProperty("status_category").GetString());
        }
        finally
        {
            station.Kill(entireProcessTree: true);
            await station.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<JsonElement> WaitForItemAsync(Workspace ws, string id, Func<JsonElement, bool> done)
    {
        var until = DateTime.UtcNow.AddSeconds(30);
        JsonElement last = default;
        while (DateTime.UtcNow < until)
        {
            (_, last) = await ws.Owner.GetAsync($"/api/v1/work-items/{id}", ws.TenantId);
            if (done(last))
            {
                return last;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException("The work item did not reach the expected state: " + last);
    }

    private static async Task<string> CreateFixtureAsync(string root)
    {
        var work = Path.Combine(root, "work");
        var bare = Path.Combine(root, "remote.git");
        Directory.CreateDirectory(work);
        await File.WriteAllTextAsync(Path.Combine(work, "a.txt"), "one\ntwo\nthree\n");
        await File.WriteAllTextAsync(Path.Combine(work, "package.json"), """{"name":"fixture"}""");
        await ShAsync("git", ["init", "-q", "-b", "main"], work);
        await ShAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "add", "."], work);
        await ShAsync("git", ["-c", "user.name=t", "-c", "user.email=t@t", "commit", "-q", "-m", "init"], work);
        await ShAsync("git", ["clone", "-q", "--bare", work, bare], root);
        return bare;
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

    private static async Task ShAsync(string file, string[] args, string directory)
    {
        var info = new ProcessStartInfo(file, args) { WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true };
        using var process = Process.Start(info)!;
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{file} {string.Join(' ', args)} failed: {error}");
    }
}
