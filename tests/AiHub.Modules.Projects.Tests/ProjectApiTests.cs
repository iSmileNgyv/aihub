using System.Net;
using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using System.Collections.Concurrent;
using AiHub.Modules.Plugins.Contracts;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tasks.Contracts;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace AiHub.Modules.Projects.Tests;

/// <summary>The real host with a fake station behind <see cref="IRunnerJobDispatcher"/> and <see cref="IRunnerDirectory"/>.</summary>
public sealed class ProjectsApiFactory : AiHubApiFactory
{
    internal FakeStation Station { get; } = new();
    internal FakeAiTasks Ai { get; } = new();
    internal ConcurrentQueue<HookRequest> Hooks { get; } = new();
    internal ConcurrentQueue<(string Tenant, string Project)> Removed { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.UseSetting("Projects:PollSeconds", "1");
        builder.UseSetting("Projects:RuntimeMonitorSeconds", "1");
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IRunnerJobDispatcher>();
            services.RemoveAll<IRunnerDirectory>();
            services.AddSingleton<IRunnerJobDispatcher>(Station);
            services.AddSingleton<IRunnerDirectory>(Station);
            services.RemoveAll<ITaskLauncher>();
            services.RemoveAll<IAgentDirectory>();
            services.AddSingleton<ITaskLauncher>(Ai);
            services.AddSingleton<IAgentDirectory>(Ai);
            services.RemoveAll<IPluginHooks>();
            services.RemoveAll<IPluginProjectLifecycle>();
            services.AddSingleton<IPluginHooks>(new RecordingPlugins(Hooks, Removed));
            services.AddSingleton<IPluginProjectLifecycle>(new RecordingPlugins(Hooks, Removed));
        });
    }
}

/// <summary>A fake agent runtime: records the launched task and lets a test decide how it ends.</summary>
internal sealed class FakeAiTasks : ITaskLauncher, IAgentDirectory
{
    private int count;
    public string? Agent { get; set; }
    public ConcurrentDictionary<string, TaskOutcome> Outcomes { get; } = new();
    public ConcurrentQueue<TaskLaunch> Launches { get; } = new();

    public Task<string?> DefaultAgentIdAsync(Subject caller, CancellationToken cancellationToken) => Task.FromResult(Agent);

    public Task<LaunchedTask> LaunchAsync(Subject caller, TaskLaunch launch, CancellationToken cancellationToken)
    {
        var id = $"tsk_fake{Interlocked.Increment(ref count)}";
        Launches.Enqueue(launch);
        Outcomes[id] = new TaskOutcome(id, launch.ProjectId, "running", null, "0");
        return Task.FromResult(new LaunchedTask(id, launch.AgentId, launch.ProjectId, "queued", DateTimeOffset.UtcNow));
    }

    public Task<TaskOutcome?> OutcomeAsync(Subject caller, string taskId, CancellationToken cancellationToken) =>
        Task.FromResult(Outcomes.GetValueOrDefault(taskId));

    public Task<IReadOnlyList<TaskProgress>> ProgressAsync(string tenantId, IReadOnlyCollection<string> taskIds, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<TaskProgress>>([]);

    public void Finish(string taskId, string status, string? summary, string cost = "0.0123") =>
        Outcomes[taskId] = Outcomes[taskId] with { Status = status, Summary = summary, Cost = cost };
}

internal sealed class RecordingPlugins(ConcurrentQueue<HookRequest> hooks, ConcurrentQueue<(string Tenant, string Project)> removed) : IPluginHooks, IPluginProjectLifecycle
{
    public Task<HookOutcome> DispatchAsync(HookRequest request, CancellationToken cancellationToken)
    {
        hooks.Enqueue(request);
        return Task.FromResult(HookOutcome.Allowed);
    }

    public Task ProjectRemovedAsync(string tenantId, string projectId, CancellationToken cancellationToken)
    {
        removed.Enqueue((tenantId, projectId));
        return Task.CompletedTask;
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SharedProjectsApiHost : ICollectionFixture<ProjectsApiFactory>
{
    public const string Name = "projects-api";
}

[Collection(SharedProjectsApiHost.Name)]
public sealed class ProjectApiTests(ProjectsApiFactory factory)
{
    private const string Projects = "/api/v1/projects";

    private static readonly Dictionary<string, string> TwoStacks = new()
    {
        ["frontend/angular.json"] = "{}",
        ["frontend/package.json"] = "{}",
        ["backend/Cargo.toml"] = "[package]\nname=\"api\"\n[dependencies]\naxum=\"0.8\"\n",
        ["backend/src/main.rs"] = "fn main() {}",
        ["backend/.env"] = "DATABASE_URL=postgres://u:p@localhost/app\n",
    };

    private static object Body(string tenantId, string name, string url = "https://github.com/acme/demo.git") =>
        new { name, engine = "git", server_id = FakeStation.RunnerFor(tenantId), source = new { kind = "git", url } };

    private static async Task<JsonElement> WaitForDetectionAsync(TestUser user, string tenantId, string id, params string[] statuses)
    {
        for (var i = 0; i < 40; i++)
        {
            var (_, body) = await user.GetAsync($"{Projects}/{id}/detection", tenantId);
            if (statuses.Contains(body.GetProperty("status").GetString()))
            {
                return body;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException("Detection did not finish");
    }

    [Fact]
    public async Task Create_clones_detects_and_confirms_services_into_aihub_yaml()
    {
        var station = factory.Station;
        var workspace = await Workspace.CreateAsync(factory);
        station.For(workspace.TenantId).Repo = TwoStacks;
        var owner = workspace.Owner;

        var (status, created) = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "Demo App"), workspace.TenantId, Guid.NewGuid().ToString());
        Assert.True(HttpStatusCode.Accepted == status, created.GetRawText());
        var id = created.GetProperty("id").GetString()!;
        Assert.StartsWith("prj_", id, StringComparison.Ordinal);
        Assert.Equal(4200, created.GetProperty("runtime").GetProperty("port").GetInt32());
        Assert.Equal("git", created.GetProperty("engine").GetString());

        var detection = await WaitForDetectionAsync(owner, workspace.TenantId, id, "done", "needs_input", "failed");
        Assert.Equal("done", detection.GetProperty("status").GetString());
        var stacks = detection.GetProperty("services").EnumerateArray().Select(x => x.GetProperty("stack_id").GetString()).ToList();
        Assert.Equal(["angular", "rust", "postgres"], stacks);
        Assert.Contains(detection.GetProperty("log").EnumerateArray(), x => x.GetProperty("message").GetString()!.Contains("angular", StringComparison.Ordinal));

        var clone = Assert.Single(station.Calls, x => x.Tool == "exec.run" && x.Input.GetProperty("worktree_id").GetString() == id).Input;
        Assert.True(clone.GetProperty("create_worktree").GetBoolean());
        Assert.Equal(id, clone.GetProperty("worktree_id").GetString());
        Assert.DoesNotContain("https://github.com", clone.GetProperty("command").GetString(), StringComparison.Ordinal);

        var (_, project) = await owner.GetAsync($"{Projects}/{id}", workspace.TenantId);
        Assert.Equal("proposed", project.GetProperty("profile_status").GetString());
        Assert.Equal("main", project.GetProperty("repo").GetProperty("default_branch").GetString());

        var services = detection.GetProperty("services").EnumerateArray().Select(x => JsonSerializer.Deserialize<Dictionary<string, object>>(x.GetRawText())).ToList();
        var (putStatus, saved) = await owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/detection/services", new { services = detection.GetProperty("services") }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, putStatus);
        Assert.Equal("done", saved.GetProperty("status").GetString());
        Assert.Contains("stack_id: angular", station.Written[(id, "aihub.yaml")], StringComparison.Ordinal);
        Assert.NotEmpty(services);
        var (_, confirmed) = await owner.GetAsync($"{Projects}/{id}", workspace.TenantId);
        Assert.Equal("confirmed", confirmed.GetProperty("profile_status").GetString());
    }

    [Fact]
    public async Task Creating_a_project_emits_project_added_and_archiving_it_clears_plugin_data()
    {
        var workspace = await Workspace.CreateAsync(factory);
        factory.Station.For(workspace.TenantId).Repo = TwoStacks;
        var (_, created) = await workspace.Owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "Plugged"), workspace.TenantId, Guid.NewGuid().ToString());
        var id = created.GetProperty("id").GetString()!;

        var hook = Assert.Single(factory.Hooks, x => x.ProjectId == id);
        Assert.Equal(HookEvents.ProjectAdded, hook.Event);
        Assert.Equal(workspace.TenantId, hook.TenantId);
        Assert.Equal("Plugged", hook.Data.GetProperty("name").GetString());
        Assert.Equal("project.added:" + id, hook.IdempotencyKey);

        Assert.Equal(HttpStatusCode.NoContent, (await workspace.Owner.CallAsync(HttpMethod.Delete, $"{Projects}/{id}", null, workspace.TenantId)).Status);
        Assert.Contains((workspace.TenantId, id), factory.Removed);
    }

    [Fact]
    public async Task Ports_are_allocated_per_server_and_freed_on_archive()
    {
        var workspace = await Workspace.CreateAsync(factory);
        factory.Station.For(workspace.TenantId).Repo = TwoStacks;
        var owner = workspace.Owner;

        var (_, first) = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "one"), workspace.TenantId, Guid.NewGuid().ToString());
        var (_, second) = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "two"), workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(4200, first.GetProperty("runtime").GetProperty("port").GetInt32());
        Assert.Equal(4201, second.GetProperty("runtime").GetProperty("port").GetInt32());

        var firstId = first.GetProperty("id").GetString()!;
        var secondId = second.GetProperty("id").GetString()!;
        var (conflict, _) = await owner.CallAsync(new HttpMethod("PATCH"), $"{Projects}/{secondId}/runtime", new { port = 4200 }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Conflict, conflict);
        var (ok, runtime) = await owner.CallAsync(new HttpMethod("PATCH"), $"{Projects}/{secondId}/runtime",
            new { ram_limit_mb = 512, sleep_after = "PT30M" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, ok);
        Assert.Equal(512, runtime.GetProperty("ram_limit_mb").GetInt32());
        var (bad, _) = await owner.CallAsync(new HttpMethod("PATCH"), $"{Projects}/{secondId}/runtime", new { sleep_after = "soon" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad);

        Assert.Equal(HttpStatusCode.NoContent, (await owner.CallAsync(HttpMethod.Delete, $"{Projects}/{firstId}", null, workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{Projects}/{firstId}", workspace.TenantId)).Status);
        var (_, third) = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "three"), workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(4200, third.GetProperty("runtime").GetProperty("port").GetInt32());

        var (_, list) = await owner.GetAsync(Projects, workspace.TenantId);
        Assert.Equal(2, list.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Validation_permissions_and_failures()
    {
        var station = factory.Station;
        var workspace = await Workspace.CreateAsync(factory);
        station.For(workspace.TenantId).Repo = TwoStacks;
        var owner = workspace.Owner;

        var withSecret = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "x", "https://user:token@github.com/a/b.git"), workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, withSecret.Status);
        var local = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "x", "/etc/passwd"), workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, local.Status);
        var wrongServer = await owner.CallAsync(HttpMethod.Post, Projects,
            new { name = "x", server_id = "rnr_other", source = new { kind = "git", url = "https://github.com/a/b.git" } }, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongServer.Status);
        var mismatch = await owner.CallAsync(HttpMethod.Post, Projects,
            new { name = "x", engine = "chronovcs", source = new { kind = "git", url = "https://github.com/a/b.git" } }, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mismatch.Status);

        var viewer = await workspace.AddMemberAsync(BuiltInRoles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "v"), workspace.TenantId, Guid.NewGuid().ToString())).Status);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(Projects, workspace.TenantId)).Status);

        station.For(workspace.TenantId).FailClone = true;
        var (_, broken) = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "broken"), workspace.TenantId, Guid.NewGuid().ToString());
        var id = broken.GetProperty("id").GetString()!;
        var detection = await WaitForDetectionAsync(owner, workspace.TenantId, id, "failed");
        Assert.Contains("Clone failed on the station", detection.GetProperty("log")[0].GetProperty("message").GetString(), StringComparison.Ordinal);
        var (_, project) = await owner.GetAsync($"{Projects}/{id}", workspace.TenantId);
        Assert.Equal("error", project.GetProperty("readiness")[0].GetProperty("status").GetString());

        var ai = await owner.CallAsync(HttpMethod.Post, $"{Projects}/{id}/detection/ai-setup", new { }, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, ai.Status);
        Assert.Equal("project_not_ready", ai.Body.GetProperty("code").GetString());
    }

    private const string AiAnswer = """
        I read docker-compose.yml and the Dockerfiles.

        ```yaml
        version: 1
        apps:
          - name: php
            path: backend
            role: backend
            stack_id: php
            port: 8000
            commands: { install: "composer install", run: "php -S 0.0.0.0:8000 -t public", evil: "rm -rf /" }
        services:
          - { name: db, kind: mysql, image: "mysql:8", role: database }
        ```
        Check the database name in .env.
        """;

    [Fact]
    public async Task Ai_setup_runs_a_read_only_agent_task_and_proposes_services_for_review()
    {
        var station = factory.Station;
        var ai = factory.Ai;
        var workspace = await Workspace.CreateAsync(factory);
        station.For(workspace.TenantId).Repo = TwoStacks;
        var owner = workspace.Owner;
        var (_, created) = await owner.CallAsync(HttpMethod.Post, Projects, Body(workspace.TenantId, "Core App"), workspace.TenantId, Guid.NewGuid().ToString());
        var id = created.GetProperty("id").GetString()!;
        await WaitForDetectionAsync(owner, workspace.TenantId, id, "done", "needs_input");
        var url = $"{Projects}/{id}/detection/ai-setup";

        ai.Agent = null;
        var none = await owner.CallAsync(HttpMethod.Post, url, new { }, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Conflict, none.Status);
        Assert.Equal("ai_setup_agent_missing", none.Body.GetProperty("code").GetString());
        Assert.Equal("/settings/models", none.Body.GetProperty("actions")[0].GetProperty("href").GetString());

        ai.Agent = "agt_configured";
        var started = await owner.CallAsync(HttpMethod.Post, url, new { service_names = new[] { "php" } }, workspace.TenantId, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Accepted, started.Status);
        var taskId = started.Body.GetProperty("task_id").GetString()!;
        Assert.Equal("running", started.Body.GetProperty("status").GetString());
        var launch = ai.Launches.Last();
        Assert.Equal(("agt_configured", id, "ask"), (launch.AgentId, launch.ProjectId, launch.Mode));
        Assert.Contains("Core App", launch.Input, StringComparison.Ordinal);
        Assert.Contains("Focus on these services first: php", launch.Input, StringComparison.Ordinal);

        var run = $"{url}/{taskId}";
        Assert.Equal("running", (await owner.GetAsync(run, workspace.TenantId)).Body.GetProperty("status").GetString());
        ai.Finish(taskId, "succeeded", AiAnswer);
        var (_, proposed) = await owner.GetAsync(run, workspace.TenantId);
        Assert.Equal("proposed", proposed.GetProperty("status").GetString());
        Assert.Equal("0.0123", proposed.GetProperty("cost").GetString());
        Assert.Contains("Check the database name", proposed.GetProperty("notes").GetString(), StringComparison.Ordinal);
        var services = proposed.GetProperty("services").EnumerateArray().ToList();
        Assert.Equal(["php", "db"], services.Select(x => x.GetProperty("name").GetString()));
        Assert.All(services, x => Assert.Equal("ai", x.GetProperty("source").GetString()));
        var commands = services[0].GetProperty("commands");
        Assert.Equal("php -S 0.0.0.0:8000 -t public", commands.GetProperty("run").GetString());
        Assert.False(commands.TryGetProperty("evil", out _));
        Assert.Equal("mysql:8", services[1].GetProperty("image").GetString());
        // Proposing never writes anything: the file appears only once the user confirms through the normal save.
        Assert.DoesNotContain("php", station.Written.TryGetValue((id, "aihub.yaml"), out var before) ? before : string.Empty, StringComparison.Ordinal);

        var (putStatus, _) = await owner.CallAsync(HttpMethod.Put, $"{Projects}/{id}/detection/services", new { services = proposed.GetProperty("services") }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.OK, putStatus);
        Assert.Contains("stack_id: php", station.Written[(id, "aihub.yaml")], StringComparison.Ordinal);

        var second = (await owner.CallAsync(HttpMethod.Post, url, new { }, workspace.TenantId, Guid.NewGuid().ToString())).Body.GetProperty("task_id").GetString()!;
        ai.Finish(second, "succeeded", "I could not work it out.");
        var failed = (await owner.GetAsync($"{url}/{second}", workspace.TenantId)).Body;
        Assert.Equal(("failed", "ai_setup_no_proposal"), (failed.GetProperty("status").GetString(), failed.GetProperty("code").GetString()));
        ai.Finish(second, "cancelled", null);
        Assert.Equal("cancelled", (await owner.GetAsync($"{url}/{second}", workspace.TenantId)).Body.GetProperty("status").GetString());
        ai.Finish(second, "waiting_input", "The model account has no quota.");
        var waiting = (await owner.GetAsync($"{url}/{second}", workspace.TenantId)).Body;
        Assert.Equal(("waiting", "The model account has no quota."), (waiting.GetProperty("status").GetString(), waiting.GetProperty("message").GetString()));
        ai.Finish(second, "failed", "Engine crashed");
        Assert.Equal("failed", (await owner.GetAsync($"{url}/{second}", workspace.TenantId)).Body.GetProperty("status").GetString());

        // A task of another project (or an unknown one) is not readable through this project.
        ai.Outcomes["tsk_other"] = new TaskOutcome("tsk_other", "prj_someone_else", "succeeded", AiAnswer, "1");
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{url}/tsk_other", workspace.TenantId)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"{url}/tsk_missing", workspace.TenantId)).Status);
        var viewer = await workspace.AddMemberAsync(BuiltInRoles.Viewer);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.CallAsync(HttpMethod.Post, url, new { }, workspace.TenantId, Guid.NewGuid().ToString())).Status);
    }
}
