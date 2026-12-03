using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AiHub.Modules.Tenancy.Tests;

namespace AiHub.Modules.Projects.Tests;

public sealed class ParallelTaskE2eTests
{
    [Fact]
    public async Task Two_live_jobs_use_independent_worktrees_and_reviews()
    {
        var binary = Environment.GetEnvironmentVariable("AIHUB_STATION_BIN");
        if (string.IsNullOrEmpty(binary) || !File.Exists(binary) || OperatingSystem.IsWindows())
            return;

        var root = Path.Combine(Path.GetTempPath(), "aihub-parallel-" + Guid.NewGuid().ToString("N"));
        var state = Path.Combine(root, "station");
        var workspaces = Path.Combine(state, "workspaces");
        Directory.CreateDirectory(workspaces);
        File.SetUnixFileMode(state, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var script = Path.Combine(root, "fake-claude");
        await File.WriteAllTextAsync(script, """
            #!/bin/sh
            printf '%s\n' "${PWD##*/}" > isolated.txt
            tries=0
            while [ ! -f "$0.go" ] && [ "$tries" -lt 120 ]; do
                sleep 1
                tries=$((tries + 1))
            done
            test -f "$0.go" || exit 1
            printf '{"type":"result","subtype":"success","result":"Worktree written"}\n'
            """);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllTextAsync(Path.Combine(state, "station.json"), """{"workspaces_dir":"workspaces"}""");
        var repo = await RealRuntimeE2eTests.CreateViteRepoAsync(root);

        await using var factory = new AgentKestrelFactory();
        await factory.InitializeAsync();
        factory.UseKestrel(0);
        factory.StartServer();
        var hub = factory.ClientOptions.BaseAddress.ToString().TrimEnd('/').Replace("[::]", "127.0.0.1", StringComparison.Ordinal)
            .Replace("0.0.0.0", "127.0.0.1", StringComparison.Ordinal);
        var workspace = await Workspace.CreateAsync(factory);
        var owner = workspace.Owner;
        var tenant = workspace.TenantId;
        await RealRuntimeE2eTests.RunAsync(binary, ["--state-dir", state, "enroll", "--hub", hub, "--token",
            await FakeEnrollment.CreateTokenAsync(owner, tenant)], root);
        var start = new ProcessStartInfo(binary, ["--state-dir", state, "run"]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["AIHUB_AGENT_BIN_CLAUDE_CODE"] = script;
        using var station = Process.Start(start)!;
        station.BeginOutputReadLine();
        station.BeginErrorReadLine();
        try
        {
            var runner = await RealRuntimeE2eTests.WaitForRunnerAsync(owner, tenant);
            var (created, project) = await owner.CallAsync(HttpMethod.Post, "/api/v1/projects",
                new { name = "Parallel fixture", engine = "git", server_id = runner, source = new { kind = "git", url = "file://" + repo } },
                tenant, Guid.NewGuid().ToString());
            Assert.Equal(HttpStatusCode.Accepted, created);
            var projectId = project.GetProperty("id").GetString()!;
            await RealRuntimeE2eTests.PollAsync(90, async () =>
            {
                var (_, detection) = await owner.GetAsync($"/api/v1/projects/{projectId}/detection", tenant);
                return detection.GetProperty("status").GetString() is "done" or "needs_input" ? detection : null;
            });

            var (agentStatus, agent) = await owner.CallAsync(HttpMethod.Post, "/api/v1/agents", new
            {
                name = "Parallel fixture coder", instructions = "Write isolated.txt",
                engine = new { kind = "cli", provider = "claude-code", model = "haiku" },
                tools = new[] { "fs.edit" }, approval_policy = new { write = "auto" },
            }, tenant);
            Assert.Equal(HttpStatusCode.Created, agentStatus);
            var agentId = agent.GetProperty("id").GetString();

            async Task<string> StartAsync(string input)
            {
                var (status, task) = await owner.CallAsync(HttpMethod.Post, "/api/v1/tasks", new { project_id = projectId, agent_id = agentId, input },
                    tenant, Guid.NewGuid().ToString());
                Assert.True(status == HttpStatusCode.Accepted, task.ToString());
                return task.GetProperty("id").GetString()!;
            }

            var tasks = await Task.WhenAll(StartAsync("Task A"), StartAsync("Task B"));
            var files = tasks.Select(id => Path.Combine(workspaces, $"{projectId}-{id}", "isolated.txt")).ToArray();
            await RealRuntimeE2eTests.PollAsync(60, () => Task.FromResult<JsonElement?>(
                files.All(File.Exists) ? JsonSerializer.SerializeToElement(true) : null));

            foreach (var task in tasks)
            {
                var (_, status) = await owner.GetAsync($"/api/v1/tasks/{task}", tenant);
                Assert.Equal("running", status.GetProperty("status").GetString());
                var (_, preview) = await owner.GetAsync($"/api/v1/tasks/{task}/preview", tenant);
                Assert.Equal("sleeping", preview.GetProperty("state").GetString());
            }
            var (_, active) = await owner.GetAsync($"/api/v1/tasks?project_id={projectId}&active=true", tenant);
            Assert.Equal(2, active.GetProperty("items").GetArrayLength());
            Assert.NotEqual(await File.ReadAllTextAsync(files[0]), await File.ReadAllTextAsync(files[1]));
            Assert.False(File.Exists(Path.Combine(workspaces, projectId, "isolated.txt")));
            var (manualStatus, manual) = await owner.CallAsync(HttpMethod.Post, "/api/v1/tasks/manual",
                new { project_id = projectId, title = "Human change" }, tenant, Guid.NewGuid().ToString());
            Assert.True(manualStatus == HttpStatusCode.Created, manual.ToString());
            var manualId = manual.GetProperty("id").GetString()!;
            var manualFile = Path.Combine(workspaces, $"{projectId}-{manualId}", "human.txt");
            await File.WriteAllTextAsync(manualFile, "independent");
            var (submitted, manualDone) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/tasks/{manualId}/submit", new { }, tenant);
            Assert.True(submitted == HttpStatusCode.OK, manualDone.ToString());
            Assert.Equal("succeeded", manualDone.GetProperty("status").GetString());

            await File.WriteAllTextAsync(script + ".go", "");

            foreach (var task in tasks)
            {
                await RealRuntimeE2eTests.PollAsync(60, async () =>
                {
                    var (_, status) = await owner.GetAsync($"/api/v1/tasks/{task}", tenant);
                    var value = status.GetProperty("status").GetString();
                    Assert.True(value != "failed", status.ToString());
                    return value == "succeeded" ? status : null;
                });
                var (_, changes) = await owner.GetAsync($"/api/v1/tasks/{task}/files", tenant);
                Assert.Contains(changes.GetProperty("files").EnumerateArray(), x => x.GetProperty("path").GetString() == "isolated.txt");
            }
            var (_, prs) = await owner.GetAsync($"/api/v1/projects/{projectId}/pull-requests?state=open", tenant);
            Assert.Equal(3, prs.GetProperty("items").GetArrayLength());

            var (rejected, _) = await owner.CallAsync(HttpMethod.Post, $"/api/v1/tasks/{tasks[0]}/review", new { decision = "reject" }, tenant);
            Assert.Equal(HttpStatusCode.OK, rejected);
            Assert.False(File.Exists(files[0]));
            Assert.True(File.Exists(files[1]));
        }
        finally
        {
            station.Kill(entireProcessTree: true);
            await station.WaitForExitAsync();
            Directory.Delete(root, recursive: true);
        }
    }
}
