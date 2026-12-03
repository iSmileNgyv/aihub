using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Repos.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wolverine;

namespace AiHub.Modules.Deploy.Tests;

/// <summary>A station that succeeds at everything (or fails commands containing <see cref="FailWhenContains"/>) and reports a commit at checkout.</summary>
internal sealed class FakeDeployStation : IRunnerJobDispatcher, IRunnerDirectory, IRepoRefs
{
    public const string Commit = "a1b2c3d4e5f60718293a4b5c6d7e8f9012345678";
    public const string Project = "prj_demo";

    private readonly ConcurrentDictionary<string, RunnerJob> jobs = new();
    private readonly ConcurrentDictionary<(string Worktree, string Path), string> files = new();
    private readonly ConcurrentDictionary<string, IReadOnlyList<RunnerJobEvent>> events = new();

    public ConcurrentQueue<(string Tool, JsonElement Input, IReadOnlyDictionary<string, string>? Secrets)> Calls { get; } = new();
    public string? FailWhenContains { get; set; }
    public bool Online { get; set; } = true;
    public string? PrecheckEvidence { get; set; }

    public static string RunnerFor(string tenantId) => "rnr_" + tenantId;

    public Task<IReadOnlyList<RunnerSummary>> ListAsync(string tenantId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RunnerSummary>>([new RunnerSummary(RunnerFor(tenantId), tenantId, "fake", "station", Online, ["exec.run"])]);

    public Task<RepoRefs> ListAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        Task.FromResult(new RepoRefs([new RepoBranch("main", Commit), new RepoBranch("develop", Commit)], ["v1.0.0"]));

    public Task<RunnerJob> DispatchAsync(RunnerJobRequest request, CancellationToken cancellationToken)
    {
        Calls.Enqueue((request.Tool, request.Input.Clone(), request.Secrets));
        var command = request.Input.TryGetProperty("command", out var c) ? c.GetString() ?? string.Empty : string.Empty;
        var failed = FailWhenContains is { } marker && command.Contains(marker, StringComparison.Ordinal);
        var lines = new List<string>();
        if (command.Contains("AIHUB_PROBE_DONE", StringComparison.Ordinal))
        {
            lines.Add("AIHUB_COMMIT=" + Commit);
            if (PrecheckEvidence is { } evidence)
            {
                lines.Add(evidence);
            }
            lines.Add("AIHUB_PROBE_DONE");
        }
        else if (command.Contains("rev-list --count", StringComparison.Ordinal))
        {
            lines.Add(command.Contains(" --not '" + Commit + "'", StringComparison.Ordinal) ? "0" : "1");
        }
        else if (command.Contains("archive", StringComparison.Ordinal))
        {
            lines.Add("AIHUB_COMMIT=" + Commit);
        }
        else if (command.Length > 0)
        {
            lines.Add("ran: " + command[..Math.Min(40, command.Length)].Replace("\n", " ", StringComparison.Ordinal));
        }

        var id = "job_" + Guid.NewGuid().ToString("N");
        var worktree = request.Input.GetProperty("worktree_id").GetString()!;
        var path = request.Input.TryGetProperty("path", out var filePath) ? filePath.GetString()! : "";
        if (request.Tool == "fs.write")
        {
            files[(worktree, path)] = request.Input.GetProperty("content").GetString()!;
        }
        var content = files.GetValueOrDefault((worktree, path));
        object output = request.Tool == "exec.run" ? new { exit_code = failed ? 1 : 0, stdout_tail = string.Join('\n', lines), stderr_tail = string.Empty }
            : new { content };
        var missing = request.Tool == "fs.read" && content is null;
        var job = new RunnerJob(id, request.TenantId, request.RunnerId, "task_x", request.Tool, 1,
            missing ? RunnerJobStatus.Failed : RunnerJobStatus.Succeeded, request.Input, JsonSerializer.SerializeToElement(output),
            missing ? new RunnerJobError("not_found", "no file", false) : null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        jobs[id] = job;
        events[id] = lines.Select((line, i) => new RunnerJobEvent(1, i + 1, "job.event", JsonSerializer.SerializeToElement(new { @event = new { type = "log", stream = "stdout", text = line } }), DateTimeOffset.UtcNow)).ToList();
        return Task.FromResult(job);
    }

    public Task<RunnerJob?> GetAsync(string tenantId, string jobId, CancellationToken cancellationToken) => Task.FromResult(jobs.GetValueOrDefault(jobId));

    public Task<IReadOnlyList<RunnerJobEvent>> GetEventsAsync(string tenantId, string jobId, long afterSeq, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<RunnerJobEvent>>((events.GetValueOrDefault(jobId) ?? []).Where(x => x.Seq > afterSeq).ToList());

    public Task<RunnerJob> WaitAsync(string tenantId, string jobId, TimeSpan timeout, CancellationToken cancellationToken) => Task.FromResult(jobs[jobId]);

    public Task SendInputAsync(string tenantId, string jobId, JsonElement data, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task CancelAsync(string tenantId, string jobId, string? reason, CancellationToken cancellationToken) => Task.CompletedTask;
}

internal sealed class FakeProject : IProjectDeployInfo
{
    public Task<ProjectDeployInfo?> GetAsync(string tenantId, string projectId, CancellationToken cancellationToken) =>
        Task.FromResult<ProjectDeployInfo?>(projectId != FakeDeployStation.Project ? null
            : new ProjectDeployInfo(FakeDeployStation.Project, "Demo", FakeDeployStation.RunnerFor(tenantId), FakeDeployStation.Project, "git", "main", 4200,
                [new DeployApp("frontend", "frontend", "vite-react", 3000, true, null), new DeployApp("api", "backend", "go", 8080, false, null)]));
}

public class DeployApiFactory : AiHubApiFactory
{
    internal FakeDeployStation Station { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IRunnerJobDispatcher>();
            services.RemoveAll<IRunnerDirectory>();
            services.RemoveAll<IProjectDeployInfo>();
            services.RemoveAll<IRepoRefs>();
            services.AddSingleton<IRunnerJobDispatcher>(Station);
            services.AddSingleton<IRunnerDirectory>(Station);
            services.AddSingleton<IProjectDeployInfo>(new FakeProject());
            services.AddSingleton<IRepoRefs>(Station);
        });
    }
}

public sealed class DeployApiTests(DeployApiFactory factory) : IClassFixture<DeployApiFactory>
{
    private static string Base => $"/api/v1/projects/{FakeDeployStation.Project}";

    private static async Task<JsonElement> EnvironmentsAsync(Workspace workspace, params object[] environments)
    {
        var (status, body) = await workspace.Owner.CallAsync(HttpMethod.Put, Base + "/environments", environments, workspace.TenantId);
        Assert.True(HttpStatusCode.OK == status, body.GetRawText());
        return body;
    }

    private static async Task<JsonElement> WaitAsync(TestUser user, string tenantId, string id, params string[] statuses)
    {
        for (var i = 0; i < 60; i++)
        {
            var (_, body) = await user.GetAsync($"{Base}/deployments/{id}", tenantId);
            if (statuses.Contains(body.GetProperty("status").GetString()))
            {
                return body;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("The deployment did not finish");
    }

    private static string Id(JsonElement element) => element.GetProperty("id").GetString()!;

    [Fact]
    public async Task Environments_are_validated_and_ports_are_unique_per_server()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var created = await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4300, auto_deploy = true });
        var staging = created[0];
        Assert.Equal(4300, staging.GetProperty("port").GetInt32());
        Assert.Equal("main", staging.GetProperty("default_source").GetProperty("name").GetString());
        Assert.Equal("http://localhost:4300", staging.GetProperty("url").GetString());
        Assert.False(staging.GetProperty("protected").GetBoolean());

        var production = await EnvironmentsAsync(workspace, new { id = Id(staging), name = "Staging", port = 4300 }, new { name = "Production", kind = "production" });
        Assert.True(production[1].GetProperty("protected").GetBoolean());
        Assert.NotEqual(4300, production[1].GetProperty("port").GetInt32());

        var owner = workspace.Owner;
        var (clash, _) = await owner.CallAsync(HttpMethod.Put, Base + "/environments", new object[] { new { name = "A", port = 4301 }, new { name = "B", port = 4301 } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, clash);
        var (auto, autoBody) = await owner.CallAsync(HttpMethod.Put, Base + "/environments", new object[] { new { name = "Production", kind = "production", auto_deploy = true } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, auto);
        Assert.Contains("auto_deploy", autoBody.GetRawText(), StringComparison.Ordinal);
        var (badPort, _) = await owner.CallAsync(HttpMethod.Put, Base + "/environments", new object[] { new { name = "C", port = 4200 } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badPort);
    }

    [Fact]
    public async Task A_member_deploys_staging_from_a_branch_and_sees_steps_and_live_log()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var staging = (await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4300 }))[0];
        var member = await workspace.AddMemberAsync("member");

        var (suggestionStatus, suggestion) = await member.GetAsync(Base + "/deployments/staging-suggestion", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, suggestionStatus);
        Assert.Equal(Id(staging), suggestion.GetProperty("environment_id").GetString());
        Assert.Equal("main", suggestion.GetProperty("branch").GetString());

        var viewer = await workspace.AddMemberAsync("viewer");
        var (viewerStatus, viewerSuggestion) = await viewer.GetAsync(Base + "/deployments/staging-suggestion", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, viewerStatus);
        Assert.Empty(viewerSuggestion.EnumerateObject());

        var (preStatus, pre) = await member.CallAsync(HttpMethod.Post, Base + "/deployments/precheck", new { environment_id = Id(staging), source = new { type = "branch", name = "main" } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, preStatus);
        Assert.True(pre.GetProperty("ok").GetBoolean());
        Assert.Equal(FakeDeployStation.Commit, pre.GetProperty("commit").GetString());
        Assert.Contains(pre.GetProperty("checks").EnumerateArray(), x => x.GetProperty("name").GetString() == "secrets");

        var (status, deployment) = await member.CallAsync(HttpMethod.Post, Base + "/deployments",
            new { environment_id = Id(staging), source = new { type = "branch", name = "main" } }, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.True(HttpStatusCode.Accepted == status, deployment.GetRawText());
        Assert.Equal("preview", deployment.GetProperty("kind").GetString());
        var done = await WaitAsync(member, workspace.TenantId, Id(deployment), "live", "failed");
        Assert.True("live" == done.GetProperty("status").GetString(), done.GetRawText());
        Assert.Equal(FakeDeployStation.Commit, done.GetProperty("commit").GetString());
        Assert.Equal("http://localhost:4300", done.GetProperty("url").GetString());
        Assert.All(done.GetProperty("steps").EnumerateArray().Where(x => !x.GetProperty("name").GetString()!.StartsWith("migrate", StringComparison.Ordinal)), x => Assert.Equal("succeeded", x.GetProperty("status").GetString()));
        Assert.Equal("skipped", done.GetProperty("steps").EnumerateArray().Single(x => x.GetProperty("name").GetString() == "migrate").GetProperty("status").GetString());

        var (envStatus, envs) = await member.GetAsync(Base + "/environments", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, envStatus);
        Assert.Equal(Id(done), envs[0].GetProperty("current_deployment_id").GetString());

        var (updatedStatus, updatedSuggestion) = await member.GetAsync(Base + "/deployments/staging-suggestion", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, updatedStatus);
        Assert.Empty(updatedSuggestion.EnumerateObject());

        var (logStatus, log) = await member.GetTextAsync($"{Base}/deployments/{Id(deployment)}/logs", workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, logStatus);
        Assert.Contains("event: log", log, StringComparison.Ordinal);
        Assert.Contains("AIHUB_COMMIT=", log, StringComparison.Ordinal);
        Assert.Contains("event: end", log, StringComparison.Ordinal);

        var mine = factory.Station.Calls.Where(x => x.Tool == "exec.run" && x.Input.GetProperty("worktree_id").GetString() == Id(staging)).ToList();
        Assert.Contains(mine, x => x.Input.GetProperty("command").GetString()!.Contains("archive", StringComparison.Ordinal));
        Assert.Contains(mine, x => x.Input.GetProperty("command").GetString()!.Contains("docker compose", StringComparison.Ordinal));
        Assert.All(mine, x => Assert.DoesNotContain("password", x.Input.GetRawText(), StringComparison.OrdinalIgnoreCase));
        Assert.Contains(mine, x => x.Secrets?.ContainsKey("env_file") == true);
    }

    [Fact]
    public async Task Production_needs_the_deploy_permission_and_an_owner_approval()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var production = (await EnvironmentsAsync(workspace, new { name = "Production", kind = "production", port = 4400 }))[0];
        var request = new { environment_id = Id(production), source = new { type = "tag", name = "v1.0.0" } };

        var member = await workspace.AddMemberAsync("member");
        Assert.Equal(HttpStatusCode.Forbidden, (await member.CallAsync(HttpMethod.Post, Base + "/deployments", request, workspace.TenantId)).Status);

        var admin = await workspace.AddMemberAsync("admin");
        var (adminStatus, adminBody) = await admin.CallAsync(HttpMethod.Post, Base + "/deployments", request, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, adminStatus);
        Assert.Equal("approval_required", adminBody.GetProperty("code").GetString());

        var (ownerStatus, deployment) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments", request, workspace.TenantId);
        Assert.True(HttpStatusCode.Accepted == ownerStatus, deployment.GetRawText());
        Assert.Equal("production", deployment.GetProperty("kind").GetString());
        var done = await WaitAsync(workspace.Owner, workspace.TenantId, Id(deployment), "live", "failed");
        Assert.Equal("live", done.GetProperty("status").GetString());
        Assert.Equal("tag", done.GetProperty("source").GetProperty("type").GetString());
    }

    [Fact]
    public async Task A_viewer_can_read_but_not_deploy_and_an_unknown_source_is_refused()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var staging = (await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4500 }))[0];
        var viewer = await workspace.AddMemberAsync("viewer");
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(Base + "/environments", workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(Base + "/deployments", workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Post, Base + "/deployments", new { environment_id = Id(staging) }, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Put, Base + "/environments", Array.Empty<object>(), workspace.TenantId)).Status);

        var (status, body) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments",
            new { environment_id = Id(staging), source = new { type = "branch", name = "nope" } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal("checks_failed", body.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments",
            new { environment_id = Id(staging), source = new { type = "branch", name = "-rf" } }, workspace.TenantId)).Status);
    }

    [Fact]
    public async Task A_failing_step_fails_the_deployment_and_the_live_release_stays()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var staging = (await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4600 }))[0];
        var source = new { type = "branch", name = "main" };
        var (_, first) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments", new { environment_id = Id(staging), source }, workspace.TenantId);
        await WaitAsync(workspace.Owner, workspace.TenantId, Id(first), "live");

        factory.Station.FailWhenContains = "port 'api' 8080";
        try
        {
            var (_, second) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments", new { environment_id = Id(staging), source }, workspace.TenantId);
            var failed = await WaitAsync(workspace.Owner, workspace.TenantId, Id(second), "failed", "live");
            Assert.Equal("failed", failed.GetProperty("status").GetString());
            Assert.Contains("health_check/api", failed.GetProperty("error").GetString(), StringComparison.Ordinal);
            var steps = failed.GetProperty("steps").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("status").GetString());
            Assert.Equal("succeeded", steps["health_check/frontend"]);
            Assert.Equal("failed", steps["health_check/api"]);
            Assert.Equal("failed", steps["health_check"]);
            Assert.Equal("pending", steps["switch_traffic"]);
            Assert.Single(factory.Station.Calls, call => call.Tool == "exec.run"
                && call.Input.GetProperty("worktree_id").GetString() == Id(staging)
                && call.Input.GetProperty("command").GetString()!.Contains("traffic switched to", StringComparison.Ordinal));
            var envs = (await workspace.Owner.GetAsync(Base + "/environments", workspace.TenantId)).Body;
            Assert.Equal(Id(first), envs[0].GetProperty("current_deployment_id").GetString());
        }
        finally
        {
            factory.Station.FailWhenContains = null;
        }
    }

    [Fact]
    public async Task Rollback_restores_a_kept_release_without_building_and_is_recorded_as_a_new_deploy()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var staging = (await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4700 }))[0];
        var owner = workspace.Owner;
        var (_, a) = await owner.CallAsync(HttpMethod.Post, Base + "/deployments", new { environment_id = Id(staging), source = new { type = "branch", name = "main" } }, workspace.TenantId);
        await WaitAsync(owner, workspace.TenantId, Id(a), "live");
        var (_, b) = await owner.CallAsync(HttpMethod.Post, Base + "/deployments", new { environment_id = Id(staging), source = new { type = "branch", name = "develop" } }, workspace.TenantId);
        await WaitAsync(owner, workspace.TenantId, Id(b), "live");
        Assert.Equal("superseded", (await owner.GetAsync($"{Base}/deployments/{Id(a)}", workspace.TenantId)).Body.GetProperty("status").GetString());

        var targets = (await owner.GetAsync($"{Base}/deployments/{Id(b)}/rollback-targets", workspace.TenantId)).Body;
        Assert.Equal([Id(a)], targets.EnumerateArray().Select(Id));
        Assert.True(targets[0].GetProperty("instant").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await owner.CallAsync(HttpMethod.Post, $"{Base}/deployments/{Id(b)}/rollback", null, workspace.TenantId)).Status);

        var member = await workspace.AddMemberAsync("member");
        Assert.Equal(HttpStatusCode.Forbidden, (await member.CallAsync(HttpMethod.Post, $"{Base}/deployments/{Id(a)}/rollback", null, workspace.TenantId)).Status);

        var (status, rollback) = await owner.CallAsync(HttpMethod.Post, $"{Base}/deployments/{Id(a)}/rollback", null, workspace.TenantId);
        Assert.True(HttpStatusCode.Accepted == status, rollback.GetRawText());
        Assert.Equal(Id(a), rollback.GetProperty("rollback_of").GetString());
        var done = await WaitAsync(owner, workspace.TenantId, Id(rollback), "live", "failed");
        Assert.Equal("live", done.GetProperty("status").GetString());
        Assert.Equal("instant", done.GetProperty("mode").GetString());
        var steps = done.GetProperty("steps").EnumerateArray().ToDictionary(x => x.GetProperty("name").GetString()!, x => x.GetProperty("status").GetString());
        Assert.Equal("skipped", steps["checkout"]);
        Assert.Equal("skipped", steps["build"]);
        Assert.Equal("succeeded", steps["switch_traffic"]);
        Assert.Equal("succeeded", steps["health_check/frontend"]);
        Assert.Equal("succeeded", steps["health_check/api"]);
        Assert.Equal("skipped", steps["build/frontend"]);
        Assert.Equal("skipped", steps["build/api"]);
        Assert.Equal("rolled_back", (await owner.GetAsync($"{Base}/deployments/{Id(b)}", workspace.TenantId)).Body.GetProperty("status").GetString());
        Assert.Equal(Id(rollback), (await owner.GetAsync(Base + "/environments", workspace.TenantId)).Body[0].GetProperty("current_deployment_id").GetString());
    }

    [Fact]
    public async Task Named_targets_can_be_cleared_and_a_request_can_still_deploy_one_app()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var staging = (await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4950, target_id = "frontend" }))[0];
        Assert.Equal("frontend", staging.GetProperty("target_id").GetString());
        var group = (await EnvironmentsAsync(workspace, new { id = Id(staging), name = "Staging", target_id = (string?)null }))[0];
        Assert.Equal(JsonValueKind.Null, group.GetProperty("target_id").ValueKind);

        var (status, deployment) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments",
            new { environment_id = Id(staging), target_id = "api", source = new { type = "branch", name = "main" } }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Accepted, status);
        var done = await WaitAsync(workspace.Owner, workspace.TenantId, Id(deployment), "live", "failed");
        Assert.Equal("live", done.GetProperty("status").GetString());
        Assert.Equal("api", done.GetProperty("target_id").GetString());
        Assert.DoesNotContain(done.GetProperty("steps").EnumerateArray(), step => step.GetProperty("name").GetString()!.Contains('/', StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_missing_build_script_reports_a_problem_code_and_a_source_action()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var staging = (await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4900 }))[0];
        factory.Station.PrecheckEvidence = "AIHUB_CHECK_0=missing_build_script";
        try
        {
            var request = new { environment_id = Id(staging), source = new { type = "branch", name = "main" } };
            var (status, problem) = await workspace.Owner.CallAsync(HttpMethod.Post, Base + "/deployments", request, workspace.TenantId);
            Assert.Equal(HttpStatusCode.Conflict, status);
            Assert.Equal("missing_build_script", problem.GetProperty("code").GetString());
            Assert.Contains("frontend", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
            Assert.Contains(problem.GetProperty("actions").EnumerateArray(), action => action.GetProperty("href").GetString()!.EndsWith("?mode=source", StringComparison.Ordinal));
        }
        finally
        {
            factory.Station.PrecheckEvidence = null;
        }
    }

    [Fact]
    public async Task A_merge_into_the_source_branch_deploys_environments_with_the_auto_rule()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var auto = (await EnvironmentsAsync(workspace, new { name = "Staging", kind = "staging", port = 4800, auto_deploy = true }))[0];
        var bus = factory.Services.GetRequiredService<IMessageBus>();
        await bus.PublishAsync(new PullRequestMerged(workspace.TenantId, FakeDeployStation.Project, "pr_1", "main", FakeDeployStation.Commit, null));

        JsonElement? first = null;
        for (var i = 0; i < 40 && first is null; i++)
        {
            var list = (await workspace.Owner.GetAsync(Base + "/deployments", workspace.TenantId)).Body.GetProperty("items");
            if (list.GetArrayLength() > 0)
            {
                first = list[0];
            }

            await Task.Delay(300);
        }

        Assert.NotNull(first);
        Assert.Equal("merge", first.Value.GetProperty("trigger").GetString());
        Assert.StartsWith("auto:merge:", first.Value.GetProperty("triggered_by").GetString(), StringComparison.Ordinal);
        Assert.Equal(Id(auto), first.Value.GetProperty("environment_id").GetString());
        var done = await WaitAsync(workspace.Owner, workspace.TenantId, Id(first.Value), "live", "failed");
        Assert.Equal("live", done.GetProperty("status").GetString());
    }
}
