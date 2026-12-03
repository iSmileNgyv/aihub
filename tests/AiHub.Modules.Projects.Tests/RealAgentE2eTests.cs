using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;

namespace AiHub.Modules.Projects.Tests;

public sealed class AgentKestrelFactory : AiHubApiFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Projects:AllowLocalSources", "true");
        builder.UseSetting("Projects:PollSeconds", "1");
        builder.UseSetting("Tasks:UseFakeExecutor", "false");
        builder.UseSetting("Models:AllowAmbientCredentials", "true");
        builder.UseSetting("Tasks:PollIntervalMs", "300");
    }
}

/// <summary>
/// The AI panel for real: native station, a Vite fixture project served from Docker, a real coding-agent CLI. A task changes the
/// page title, a shell command that matches an "ask" rule produces an approval, approving finishes the task with a diff and an automatic pull request on the task's branch;
/// the preview shows the change before review. Runs only with <c>AIHUB_STATION_BIN</c>, Docker and
/// <c>AIHUB_E2E_AGENT=claude-code|codex|gemini (agy; no Docker needed for the Plan/Ask test)</c> (the CLI must already be logged in on this machine). Costs a few cents of agent usage.
/// </summary>
public sealed class RealAgentE2eTests
{
    private const string NewTitle = "Agent Title";
    private static readonly HttpClient Browser = new() { Timeout = TimeSpan.FromSeconds(10) };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Task_preview_is_separate_and_stops_after_review(bool merge)
    {
        var binary = Environment.GetEnvironmentVariable("AIHUB_STATION_BIN");
        var provider = Environment.GetEnvironmentVariable("AIHUB_E2E_AGENT");
        if (string.IsNullOrEmpty(binary) || !File.Exists(binary) || string.IsNullOrEmpty(provider) || !await RealRuntimeE2eTests.DockerAnswersAsync())
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "aihub-agent-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "station");
        Directory.CreateDirectory(Path.Combine(state, "workspaces"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await File.WriteAllTextAsync(Path.Combine(state, "station.json"), """{"workspaces_dir":"workspaces"}""");
        var repo = await RealRuntimeE2eTests.CreateViteRepoAsync(root);

        await using var factory = new AgentKestrelFactory();
        await factory.InitializeAsync();
        factory.UseKestrel(0);
        factory.StartServer();
        var hub = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/').Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var tenant = workspace.TenantId;
        await RealRuntimeE2eTests.RunAsync(binary, ["--state-dir", state, "enroll", "--hub", hub, "--token", await FakeEnrollment.CreateTokenAsync(owner, tenant)], root);
        using var station = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(binary, ["--state-dir", state, "run"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        string? projectId = null;
        string? previewTaskId = null;
        try
        {
            var runnerId = await RealRuntimeE2eTests.WaitForRunnerAsync(owner, tenant);
            var (created, project) = await owner.CallAsync(HttpMethod.Post, "/api/v1/projects",
                new { name = "Vite Fixture", engine = "git", server_id = runnerId, source = new { kind = "git", url = "file://" + repo } }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, created);
            projectId = project.GetProperty("id").GetString()!;
            var (allocated, _) = await owner.CallAsync(HttpMethod.Patch, $"/api/v1/projects/{projectId}/runtime",
                new { port = AvailablePort() }, tenant);
            Assert.Equal(HttpStatusCode.OK, allocated);
            var detection = await RealRuntimeE2eTests.PollAsync(90, async () =>
            {
                var (_, body) = await owner.GetAsync($"/api/v1/projects/{projectId}/detection", tenant);
                return body.GetProperty("status").GetString() is "done" or "needs_input" or "failed" ? body : null;
            });
            await owner.CallAsync(HttpMethod.Put, $"/api/v1/projects/{projectId}/detection/services", new { services = detection.GetProperty("services") }, tenant);
            await owner.CallAsync(HttpMethod.Post, $"/api/v1/projects/{projectId}/runtime/actions", new { action = "start" }, tenant);
            var runtime = await RealRuntimeE2eTests.PollAsync(300, async () =>
            {
                var (_, body) = await owner.GetAsync($"/api/v1/projects/{projectId}/runtime", tenant);
                return body.GetProperty("state").GetString() == "running" ? body : null;
            });
            var url = runtime.GetProperty("preview_url").GetString()!;
            Assert.Contains("Fixture Title", await Browser.GetStringAsync(url + "/"), StringComparison.Ordinal);
            var compose = "aihub-" + projectId.ToLowerInvariant();
            var container = await RealRuntimeE2eTests.DockerAsync("ps", "-q", "--filter", "label=com.docker.compose.project=" + compose);
            Assert.NotEmpty(container);

            // Permissions: shell commands ask (the default), edits are allowed.
            var (_, permissions) = await owner.CallAsync(HttpMethod.Put, "/api/v1/agent-permissions",
                new { categories = new Dictionary<string, string> { ["run_commands"] = "ask", ["edit_files"] = "allow" }, rules = new[] { new { pattern = "git status*", action = "ask" } } }, tenant);
            Assert.Equal("ask", permissions.GetProperty("categories").GetProperty("run_commands").GetString());

            var (agentStatus, agent) = await owner.CallAsync(HttpMethod.Post, "/api/v1/agents", new
            {
                name = "Coder",
                instructions = "Be brief.",
                engine = new { kind = "cli", provider, model = provider switch { "claude-code" => "haiku", "gemini" => "gemini-3.8-flash-low", _ => Environment.GetEnvironmentVariable("AIHUB_E2E_MODEL") ?? "gpt-5.1-codex-mini" } },
                tools = new[] { "fs.edit" },
                approval_policy = new { write = "ask" },
            }, tenant);
            Assert.Equal(HttpStatusCode.Created, agentStatus);

            var (taskStatus, task) = await owner.CallAsync(HttpMethod.Post, "/api/v1/tasks", new
            {
                agent_id = agent.GetProperty("id").GetString(),
                project_id = projectId,
                input = $"Change the <title> in index.html to '{NewTitle}'. Then run `git status --short` in the shell and tell me its output. Do nothing else.",
                mode = "agent",
            }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, taskStatus);
            var taskId = task.GetProperty("id").GetString()!;
            previewTaskId = taskId;

            var approval = await RealRuntimeE2eTests.PollAsync(240, async () =>
            {
                var (_, current) = await owner.GetAsync($"/api/v1/tasks/{taskId}", tenant);
                if (current.GetProperty("status").GetString() is "failed" or "cancelled" or "succeeded")
                {
                    var (_, log) = await owner.GetAsync($"/api/v1/tasks/{taskId}/events?limit=200", tenant);
                    Assert.Fail(current.GetRawText() + "\n" + log.GetRawText());
                }

                var (_, page) = await owner.GetAsync("/api/v1/approvals", tenant);
                return page.GetProperty("items").EnumerateArray().Where(x => x.GetProperty("task_id").GetString() == taskId).Select(x => (JsonElement?)x).FirstOrDefault();
            });
            Assert.Equal("exec.run", approval.GetProperty("tool").GetString());
            Assert.Contains("git status", approval.GetProperty("input").GetProperty("command").GetString(), StringComparison.Ordinal);
            var (_, sleeping) = await owner.GetAsync($"/api/v1/tasks/{taskId}/preview", tenant);
            Assert.Equal("sleeping", sleeping.GetProperty("state").GetString());
            var (opened, openedPreview) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/tasks/{taskId}/preview", new { open = true }, tenant);
            Assert.True(opened == HttpStatusCode.OK, openedPreview.GetRawText());
            var taskRuntime = await RealRuntimeE2eTests.PollAsync(300, async () =>
            {
                var (_, body) = await owner.GetAsync($"/api/v1/tasks/{taskId}/preview", tenant);
                Assert.True(body.GetProperty("state").GetString() != "crashed", body.GetRawText());
                return body.GetProperty("state").GetString() == "running" ? body : null;
            });
            var taskUrl = taskRuntime.GetProperty("preview_url").GetString()!;
            Assert.NotEqual(url, taskUrl);
            Assert.Contains(NewTitle, await Browser.GetStringAsync(taskUrl + "/"), StringComparison.Ordinal);
            Assert.Contains("Fixture Title", await Browser.GetStringAsync(url + "/"), StringComparison.Ordinal);

            var (decided, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/approvals/{approval.GetProperty("id").GetString()}/decision", new { decision = "approve" }, tenant);
            Assert.Equal(HttpStatusCode.OK, decided);

            var finished = await RealRuntimeE2eTests.PollAsync(240, async () =>
            {
                var (_, body) = await owner.GetAsync($"/api/v1/tasks/{taskId}", tenant);
                var status = body.GetProperty("status").GetString();
                Assert.True(status is "queued" or "running" or "waiting_approval" or "succeeded", body.GetRawText());
                return status == "succeeded" ? body : null;
            });
            Assert.Equal("pending", finished.GetProperty("review").GetString());

            var (_, files) = await owner.GetAsync($"/api/v1/tasks/{taskId}/files", tenant);
            Assert.Contains(files.GetProperty("files").EnumerateArray(), file => file.GetProperty("path").GetString() == "index.html");
            var (_, diff) = await owner.GetAsync($"/api/v1/tasks/{taskId}/files/diff?path=index.html", tenant);
            Assert.True(diff.GetProperty("hunks").GetArrayLength() > 0, diff.GetRawText());
            var (_, events) = await owner.GetAsync($"/api/v1/tasks/{taskId}/events?limit=200", tenant);
            var kinds = events.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("kind").GetString()).ToHashSet();
            Assert.Contains("tool_call", kinds);
            Assert.Contains("tool_result", kinds);
            Assert.Contains("approval", kinds);

            var (_, prs) = await owner.GetAsync($"/api/v1/projects/{projectId}/pull-requests?state=open", tenant);
            var pr = prs.GetProperty("items").EnumerateArray().Single(x => x.GetProperty("task_id").GetString() == taskId);
            Assert.Equal("agent", pr.GetProperty("opened_by").GetProperty("type").GetString());
            Assert.True(pr.GetProperty("opened_automatically").GetBoolean());
            Assert.Equal($"task/{taskId}", pr.GetProperty("source_branch").GetString());

            if (merge)
            {
                var (merged, mergedPr) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/pull-requests/{pr.GetProperty("id").GetString()}/merge", new { method = "merge" }, tenant);
                Assert.True(merged == HttpStatusCode.OK, mergedPr.GetRawText());
            }
            else
            {
                var (rejected, review) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/tasks/{taskId}/review", new { decision = "reject" }, tenant);
                Assert.True(rejected == HttpStatusCode.OK, review.GetRawText());
                Assert.Equal("rejected", review.GetProperty("review").GetString());
            }

            await AssertPreviewAsync("main", null, merge ? NewTitle : "Fixture Title");
            var (_, closedPreview) = await owner.GetAsync($"/api/v1/tasks/{taskId}/preview", tenant);
            Assert.Equal("unavailable", closedPreview.GetProperty("state").GetString());
            var (_, returned) = await owner.GetAsync($"/api/v1/projects/{projectId}/runtime", tenant);
            Assert.Null(returned.GetProperty("preview_task_id").GetString());
            Assert.Equal(container, await RealRuntimeE2eTests.DockerAsync("ps", "-q", "--filter", "label=com.docker.compose.project=" + compose));

            async Task AssertPreviewAsync(string branch, string? following, string title)
            {
                await RealRuntimeE2eTests.PollAsync(40, async () =>
                {
                    var (_, current) = await owner.GetAsync($"/api/v1/projects/{projectId}/runtime", tenant);
                    if (current.GetProperty("state").GetString() != "running" ||
                        current.GetProperty("preview_ref").GetString() != branch ||
                        current.GetProperty("following_task_id").GetString() != following)
                    {
                        return null;
                    }

                    var html = await Browser.GetStringAsync(url + "/");
                    return html.Contains(title, StringComparison.Ordinal) ? html : null;
                }, 500);
            }
        }
        finally
        {
            if (projectId is not null)
            {
                if (previewTaskId is not null)
                {
                    var taskDirectory = Path.Combine(state, "workspaces", projectId);
                    var taskFile = Path.Combine(taskDirectory, ".aihub", "task-previews", previewTaskId, "docker-compose.yml");
                    if (File.Exists(taskFile))
                        await RealRuntimeE2eTests.DockerAsync("compose", "-p", $"aihub-{projectId}-{previewTaskId}".ToLowerInvariant(),
                            "-f", taskFile, "--project-directory", taskDirectory, "down", "--volumes");
                }
                await RealRuntimeE2eTests.DockerAsync("compose", "-p", "aihub-" + projectId.ToLowerInvariant(), "down", "--remove-orphans");
            }

            station.Kill(entireProcessTree: true);
            await station.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    /// <summary>
    /// Plan and Ask with the real CLI (same gates as above, no Docker needed: the runtime is never started). Plan: the agent only
    /// proposes a plan (nothing changes), approving it makes the same session implement it on a task branch. Ask: an answer, no diff, no PR.
    /// </summary>
    [Fact]
    public async Task Plan_waits_for_approval_then_implements_and_ask_only_answers()
    {
        var binary = Environment.GetEnvironmentVariable("AIHUB_STATION_BIN");
        var provider = Environment.GetEnvironmentVariable("AIHUB_E2E_AGENT");
        if (string.IsNullOrEmpty(binary) || !File.Exists(binary) || string.IsNullOrEmpty(provider))
        {
            return;
        }

        var root = Path.Combine(Path.GetTempPath(), "aihub-plan-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "station");
        Directory.CreateDirectory(Path.Combine(state, "workspaces"));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        await File.WriteAllTextAsync(Path.Combine(state, "station.json"), """{"workspaces_dir":"workspaces"}""");
        var repo = await RealRuntimeE2eTests.CreateViteRepoAsync(root);

        await using var factory = new AgentKestrelFactory();
        await factory.InitializeAsync();
        factory.UseKestrel(0);
        factory.StartServer();
        var hub = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/').Replace("[::]", "127.0.0.1", StringComparison.Ordinal).Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var tenant = workspace.TenantId;
        await RealRuntimeE2eTests.RunAsync(binary, ["--state-dir", state, "enroll", "--hub", hub, "--token", await FakeEnrollment.CreateTokenAsync(owner, tenant)], root);
        using var station = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(binary, ["--state-dir", state, "run"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        try
        {
            var runnerId = await RealRuntimeE2eTests.WaitForRunnerAsync(owner, tenant);
            var (created, project) = await owner.CallAsync(HttpMethod.Post, "/api/v1/projects",
                new { name = "Vite Fixture", engine = "git", server_id = runnerId, source = new { kind = "git", url = "file://" + repo } }, tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, created);
            var projectId = project.GetProperty("id").GetString()!;
            await RealRuntimeE2eTests.PollAsync(90, async () =>
            {
                var (_, body) = await owner.GetAsync($"/api/v1/projects/{projectId}/detection", tenant);
                return body.GetProperty("status").GetString() is "done" or "needs_input" or "failed" ? body : null;
            });

            // Everything is allowed by policy: Plan and Ask must stay read-only anyway.
            await owner.CallAsync(HttpMethod.Put, "/api/v1/agent-permissions",
                new { categories = new Dictionary<string, string> { ["run_commands"] = "allow", ["edit_files"] = "allow" }, rules = Array.Empty<object>() }, tenant);
            var (agentStatus, agent) = await owner.CallAsync(HttpMethod.Post, "/api/v1/agents", new
            {
                name = "Coder", instructions = "Be brief.",
                engine = new { kind = "cli", provider, model = provider switch { "claude-code" => "haiku", "gemini" => "gemini-3.8-flash-low", _ => Environment.GetEnvironmentVariable("AIHUB_E2E_MODEL") ?? "gpt-5.1-codex-mini" } },
                tools = new[] { "fs.edit" }, approval_policy = new { write = "auto" },
            }, tenant);
            Assert.Equal(HttpStatusCode.Created, agentStatus);
            var agentId = agent.GetProperty("id").GetString();

            async Task<string> CreateAsync(string mode, string input)
            {
                var (status, task) = await owner.CallAsync(HttpMethod.Post, "/api/v1/tasks", new { agent_id = agentId, project_id = projectId, input, mode }, tenant, Guid.NewGuid().ToString());
                Assert.Equal(HttpStatusCode.Accepted, status);
                return task.GetProperty("id").GetString()!;
            }

            async Task<JsonElement> WaitAsync(string id, params string[] statuses) => await RealRuntimeE2eTests.PollAsync(240, async () =>
            {
                var (_, current) = await owner.GetAsync($"/api/v1/tasks/{id}", tenant);
                var now = current.GetProperty("status").GetString();
                if (statuses.Contains(now))
                {
                    return current;
                }

                if (now is "failed" or "cancelled" or "succeeded" or "waiting_approval")
                {
                    var (_, log) = await owner.GetAsync($"/api/v1/tasks/{id}/events?limit=200", tenant);
                    Assert.Fail(current.GetRawText() + "\n" + log.GetRawText());
                }

                return null;
            });

            async Task<JsonElement[]> EventsAsync(string id) =>
                (await owner.GetAsync($"/api/v1/tasks/{id}/events?limit=200", tenant)).Item2.GetProperty("items").EnumerateArray().ToArray();

            async Task<JsonElement[]> FilesAsync(string id) =>
                (await owner.GetAsync($"/api/v1/tasks/{id}/files", tenant)).Item2.GetProperty("files").EnumerateArray().ToArray();

            var planId = await CreateAsync("plan", "Change the <title> in index.html to 'Planned Title'. Plan it first.");
            await WaitAsync(planId, "waiting_plan_approval");
            var plan = Assert.Single(await EventsAsync(planId), x => x.GetProperty("kind").GetString() == "plan").GetProperty("data");
            Assert.Equal("proposed", plan.GetProperty("state").GetString());
            Assert.False(string.IsNullOrWhiteSpace(plan.GetProperty("content").GetString()));
            Assert.Empty(await FilesAsync(planId));

            var (approved, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/tasks/{planId}/plan", new { decision = "approve" }, tenant);
            Assert.Equal(HttpStatusCode.Accepted, approved);
            var done = await WaitAsync(planId, "succeeded");
            Assert.True(done.GetProperty("review").GetString() == "pending", done.GetRawText() + "\n" + string.Join("\n", (await EventsAsync(planId)).Select(x => x.GetRawText())));
            Assert.Contains(await FilesAsync(planId), file => file.GetProperty("path").GetString() == "index.html");
            var (rejected, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/tasks/{planId}/review", new { decision = "reject" }, tenant);
            Assert.Equal(HttpStatusCode.OK, rejected);

            var askId = await CreateAsync("ask", "What is the <title> of index.html right now? Answer in one short sentence; do not change anything.");
            var asked = await WaitAsync(askId, "succeeded");
            Assert.True(asked.GetProperty("review").ValueKind is JsonValueKind.Null or JsonValueKind.Undefined, asked.GetRawText());
            Assert.Empty(await FilesAsync(askId));
            var askEvents = await EventsAsync(askId);
            Assert.Contains(askEvents, x => x.GetProperty("kind").GetString() == "message" && x.GetProperty("actor").GetString() == "agent"
                && x.GetProperty("data").GetProperty("content").GetString()!.Contains("Fixture Title", StringComparison.Ordinal));
            Assert.DoesNotContain(askEvents, x => x.GetProperty("kind").GetString() is "file_change" or "plan");
            var (_, prs) = await owner.GetAsync($"/api/v1/projects/{projectId}/pull-requests?state=open", tenant);
            Assert.DoesNotContain(prs.GetProperty("items").EnumerateArray(), x => x.GetProperty("task_id").GetString() == askId);
        }
        finally
        {
            station.Kill(entireProcessTree: true);
            await station.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }

    private static int AvailablePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }
}
